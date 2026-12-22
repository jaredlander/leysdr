// SPDX-License-Identifier: GPL-3.0-or-later

// This process and the programs it starts, on Win32.

#ifdef _WIN32

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmsystem.h>

#include <fcntl.h>
#include <io.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "internal.h"
#include "leyline_os.h"

#ifdef _MSC_VER
#pragma comment(lib, "winmm")
#endif

// MARK: This process

size_t leyos_executable_path(char *buffer, size_t capacity) {
    static wchar_t raw[32768], resolved[32768];
    static SRWLOCK lock = SRWLOCK_INIT;
    size_t length = 0;
    AcquireSRWLockExclusive(&lock);
    DWORD count = GetModuleFileNameW(NULL, raw, 32768);
    if (count > 0 && count < 32768) {
        const wchar_t *path = raw;
        // Through any symbolic link, so what sits beside the real file is found.
        HANDLE handle = CreateFileW(raw, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                                    OPEN_EXISTING, 0, NULL);
        if (handle != INVALID_HANDLE_VALUE) {
            DWORD got = GetFinalPathNameByHandleW(handle, resolved, 32768, FILE_NAME_NORMALIZED);
            // \\?\C:\... names the drive; \\?\UNC\... is left as GetModuleFileName gave it.
            if (got > 6 && got < 32768 && wcsncmp(resolved, L"\\\\?\\", 4) == 0 && resolved[5] == L':') path = resolved + 4;
            CloseHandle(handle);
        }
        int wrote = WideCharToMultiByte(CP_UTF8, 0, path, -1, buffer, (int)capacity, NULL, NULL);
        length = wrote > 0 ? (size_t)wrote - 1 : 0;
    }
    ReleaseSRWLockExclusive(&lock);
    return length;
}

int64_t leyos_wall_clock_ns(void) {
    FILETIME now;
    GetSystemTimePreciseAsFileTime(&now);
    // 100 ns ticks since 1601, to nanoseconds since 1970.
    int64_t ticks = (int64_t)(((uint64_t)now.dwHighDateTime << 32) | now.dwLowDateTime);
    return (ticks - 116444736000000000LL) * 100;
}

void leyos_fine_timers(void) { timeBeginPeriod(1); }

void leyos_raise_thread(void) { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST); }

void leyos_name_thread(const char *name) {
    wchar_t wide[128];
    if (MultiByteToWideChar(CP_UTF8, 0, name, -1, wide, 128) > 0) SetThreadDescription(GetCurrentThread(), wide);
}

static void (*stop_handler)(void);

static BOOL WINAPI on_console_event(DWORD event) {
    if (!stop_handler) return FALSE;
    stop_handler();
    // Windows ends the process when this returns for these, so hold on while the daemon tears down
    // and exits by itself; the system stops waiting after a few seconds.
    if (event == CTRL_CLOSE_EVENT || event == CTRL_LOGOFF_EVENT || event == CTRL_SHUTDOWN_EVENT) Sleep(INFINITE);
    return TRUE;
}

static DWORD WINAPI wait_for_stop(void *event) {
    while (WaitForSingleObject(event, INFINITE) == WAIT_OBJECT_0) stop_handler();
    return 0;
}

int leyos_on_stop(void (*handler)(void)) {
    wchar_t name[64];
    stop_handler = handler;
    SetConsoleCtrlHandler(on_console_event, TRUE);
    swprintf(name, 64, L"Local\\leylined-stop-%lu", GetCurrentProcessId());
    HANDLE event = CreateEventW(NULL, FALSE, FALSE, name);
    HANDLE thread = event ? CreateThread(NULL, 0, wait_for_stop, event, 0, NULL) : NULL;
    if (!thread) {
        if (event) CloseHandle(event);
        return -1;
    }
    CloseHandle(thread);
    return 0;
}

size_t leyos_error_text(uint32_t code, char *buffer, size_t capacity) {
    wchar_t wide[512];
    if (capacity == 0) return 0;
    DWORD count = FormatMessageW(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, NULL, code, 0, wide, 512, NULL);
    while (count > 0 && (wide[count - 1] == L'\n' || wide[count - 1] == L'\r' || wide[count - 1] == L'.')) count--;
    int wrote = count > 0 ? WideCharToMultiByte(CP_UTF8, 0, wide, (int)count, buffer, (int)capacity - 1, NULL, NULL) : 0;
    if (wrote <= 0) return (size_t)snprintf(buffer, capacity, "Windows error %lu", (unsigned long)code);
    buffer[wrote] = 0;
    return (size_t)wrote;
}

// MARK: Child programs

struct leyos_child {
    HANDLE process;
};

/** Room for a pipe between two reads: more than a second of what any decoder is sent. */
#define PIPE_BYTES (1024 * 1024)

/** Every child belongs to one job that ends them all when this process goes, however it goes. */
static HANDLE children_job(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    static HANDLE job;
    BOOL first = FALSE;
    if (InitOnceBeginInitialize(&once, 0, &first, NULL) && first) {
        job = CreateJobObjectW(NULL, NULL);
        if (job) {
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits;
            memset(&limits, 0, sizeof(limits));
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits));
        }
        InitOnceComplete(&once, 0, NULL);
    }
    return job;
}

/** Appends `arg` to `line` quoted so the C runtime's parser reads it back unchanged. */
static wchar_t *append_quoted(wchar_t *line, const wchar_t *arg) {
    *line++ = L'"';
    for (;;) {
        size_t slashes = 0;
        while (*arg == L'\\') {
            arg++;
            slashes++;
        }
        // Backslashes are literal unless a quote follows them.
        size_t copies = *arg == L'"' ? slashes * 2 + 1 : *arg ? slashes : slashes * 2;
        while (copies--) *line++ = L'\\';
        if (!*arg) break;
        *line++ = *arg++;
    }
    *line++ = L'"';
    return line;
}

static wchar_t *join_arguments(const char *executable, const char *const *argv, size_t argc) {
    size_t room = strlen(executable) * 2 + 4;
    for (size_t i = 0; i < argc; i++) room += strlen(argv[i]) * 2 + 4;
    wchar_t *line = malloc(room * sizeof(wchar_t));
    wchar_t *end = line;
    for (size_t i = 0; line && i <= argc; i++) {
        wchar_t *arg = leyos_wide(i == 0 ? executable : argv[i - 1]);
        if (!arg) {
            free(line);
            return NULL;
        }
        if (i > 0) *end++ = L' ';
        end = append_quoted(end, arg);
        free(arg);
    }
    if (end) *end = 0;
    return line;
}

static wchar_t *join_environment(const char *const *entries, size_t count) {
    size_t room = 2;
    for (size_t i = 0; i < count; i++) room += strlen(entries[i]) + 1;
    wchar_t *block = calloc(room, sizeof(wchar_t));
    wchar_t *end = block;
    for (size_t i = 0; block && i < count; i++) {
        wchar_t *entry = leyos_wide(entries[i]);
        if (!entry) continue;
        size_t length = wcslen(entry) + 1;
        memcpy(end, entry, length * sizeof(wchar_t));
        end += length;
        free(entry);
    }
    return block;
}

/** A pipe with neither end inherited yet. */
static int make_pipe(HANDLE *read_end, HANDLE *write_end) { return CreatePipe(read_end, write_end, NULL, PIPE_BYTES); }

/** One of our standard handles for a child to share, or NUL when we have none. */
static HANDLE shared_output(DWORD which) {
    HANDLE ours = GetStdHandle(which), copy = NULL;
    if (ours && ours != INVALID_HANDLE_VALUE &&
        DuplicateHandle(GetCurrentProcess(), ours, GetCurrentProcess(), &copy, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
        return copy;
    }
    return CreateFileW(L"NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, 0, NULL);
}

static void close_handle(HANDLE handle) {
    if (handle && handle != INVALID_HANDLE_VALUE) CloseHandle(handle);
}

static int descriptor_for(HANDLE handle, int flags) {
    int fd = _open_osfhandle((intptr_t)handle, flags | _O_BINARY | _O_NOINHERIT);
    if (fd < 0) CloseHandle(handle);
    return fd;
}

uint32_t leyos_spawn(const char *executable, const char *const *argv, size_t argc, const char *command_line,
                     const char *directory, const char *const *environment, size_t environment_count,
                     int share_output, leyos_spawned *out) {
    HANDLE theirs[3] = {0}, ours[3] = {0};
    PROCESS_INFORMATION info = {0};
    DWORD error = 0;
    STARTUPINFOEXW startup;
    memset(&startup, 0, sizeof(startup));
    SIZE_T list_size = 0;
    memset(out, 0, sizeof(*out));
    out->input = out->output = out->errors = -1;

    wchar_t *program = leyos_wide(executable);
    wchar_t *line = command_line ? leyos_wide(command_line) : join_arguments(executable, argv, argc);
    wchar_t *folder = directory ? leyos_wide(directory) : NULL;
    wchar_t *block = environment ? join_environment(environment, environment_count) : NULL;
    if (!program || !line || (directory && !folder) || (environment && !block)) {
        error = ERROR_INVALID_PARAMETER;
        goto done;
    }
    if (!make_pipe(&theirs[0], &ours[0])) {
        error = GetLastError();
        goto done;
    }
    if (share_output) {
        theirs[1] = shared_output(STD_OUTPUT_HANDLE);
        theirs[2] = shared_output(STD_ERROR_HANDLE);
    } else if (!make_pipe(&ours[1], &theirs[1]) || !make_pipe(&ours[2], &theirs[2])) {
        error = GetLastError();
        goto done;
    }
    for (int i = 0; i < 3; i++) SetHandleInformation(theirs[i], HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);

    // The handle list keeps a child from inheriting the pipes of another being started at the same
    // moment, which would hold that one's stdin open after we close it.
    InitializeProcThreadAttributeList(NULL, 1, 0, &list_size);
    startup.lpAttributeList = malloc(list_size);
    if (!startup.lpAttributeList || !InitializeProcThreadAttributeList(startup.lpAttributeList, 1, 0, &list_size)) {
        error = startup.lpAttributeList ? GetLastError() : ERROR_OUTOFMEMORY;
        free(startup.lpAttributeList);
        startup.lpAttributeList = NULL;
        goto done;
    }
    if (!UpdateProcThreadAttribute(startup.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, theirs,
                                   sizeof(theirs), NULL, NULL)) {
        error = GetLastError();
        goto done;
    }
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = theirs[0];
    startup.StartupInfo.hStdOutput = theirs[1];
    startup.StartupInfo.hStdError = theirs[2];
    // Suspended until it is in the job, so it cannot start a child of its own outside it.
    if (!CreateProcessW(program, line, NULL, NULL, TRUE,
                        EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED,
                        block, folder, &startup.StartupInfo, &info)) {
        error = GetLastError();
        goto done;
    }
    if (children_job()) AssignProcessToJobObject(children_job(), info.hProcess);
    leyos_child *child = malloc(sizeof(*child));
    if (!child) {
        TerminateProcess(info.hProcess, 1);
        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        error = ERROR_OUTOFMEMORY;
        goto done;
    }
    ResumeThread(info.hThread);
    CloseHandle(info.hThread);
    child->process = info.hProcess;
    out->child = child;
    out->pid = info.dwProcessId;
    out->input = descriptor_for(ours[0], _O_WRONLY);
    if (ours[1]) out->output = descriptor_for(ours[1], _O_RDONLY);
    if (ours[2]) out->errors = descriptor_for(ours[2], _O_RDONLY);
    memset(ours, 0, sizeof(ours));

done:
    if (startup.lpAttributeList) {
        DeleteProcThreadAttributeList(startup.lpAttributeList);
        free(startup.lpAttributeList);
    }
    for (int i = 0; i < 3; i++) {
        close_handle(theirs[i]);
        close_handle(ours[i]);
    }
    free(program);
    free(line);
    free(folder);
    free(block);
    return error;
}

int leyos_child_wait(leyos_child *child, uint32_t milliseconds, int32_t *status) {
    if (WaitForSingleObject(child->process, milliseconds) != WAIT_OBJECT_0) return 0;
    DWORD code = 0;
    GetExitCodeProcess(child->process, &code);
    *status = (int32_t)code;
    return 1;
}

void leyos_child_kill(leyos_child *child) { TerminateProcess(child->process, 1); }

void leyos_child_free(leyos_child *child) {
    CloseHandle(child->process);
    free(child);
}

#endif // _WIN32
