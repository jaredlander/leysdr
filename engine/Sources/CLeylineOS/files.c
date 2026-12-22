// SPDX-License-Identifier: GPL-3.0-or-later

// Files as the engine uses them on POSIX, on Win32.

#ifdef _WIN32

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <sddl.h>

#include <errno.h>
#include <fcntl.h>
#include <io.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "internal.h"
#include "leyline_os.h"

#ifdef _MSC_VER
#pragma comment(lib, "advapi32")
#endif

wchar_t *leyos_wide(const char *text) {
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, -1, NULL, 0);
    wchar_t *wide = count > 0 ? malloc((size_t)count * sizeof(wchar_t)) : NULL;
    if (!wide) {
        errno = count > 0 ? ENOMEM : EILSEQ;
        return NULL;
    }
    MultiByteToWideChar(CP_UTF8, 0, text, -1, wide, count);
    return wide;
}

void leyos_set_errno(unsigned long code) {
    switch (code) {
    case ERROR_FILE_NOT_FOUND:
    case ERROR_PATH_NOT_FOUND:
    case ERROR_INVALID_DRIVE:
    case ERROR_INVALID_NAME:
    case ERROR_BAD_NETPATH:
        errno = ENOENT;
        break;
    case ERROR_ACCESS_DENIED:
    case ERROR_SHARING_VIOLATION:
    case ERROR_LOCK_VIOLATION:
        errno = EACCES;
        break;
    case ERROR_FILE_EXISTS:
    case ERROR_ALREADY_EXISTS:
        errno = EEXIST;
        break;
    case ERROR_DISK_FULL:
    case ERROR_HANDLE_DISK_FULL:
        errno = ENOSPC;
        break;
    case ERROR_BROKEN_PIPE:
    case ERROR_NO_DATA:
        errno = EPIPE;
        break;
    case ERROR_TOO_MANY_OPEN_FILES:
        errno = EMFILE;
        break;
    case ERROR_INVALID_HANDLE:
        errno = EBADF;
        break;
    default:
        errno = EIO;
    }
}

int leyos_open(const char *path, int mode, int owner_only) {
    static const struct {
        DWORD access, disposition;
        int flags;
    } modes[] = {
        [LEYOS_READ] = {GENERIC_READ, OPEN_EXISTING, _O_RDONLY},
        [LEYOS_TRUNCATE] = {GENERIC_WRITE, CREATE_ALWAYS, _O_WRONLY},
        // FILE_APPEND_DATA without FILE_WRITE_DATA: every write lands at the end, whoever else writes.
        [LEYOS_APPEND] = {FILE_APPEND_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE, OPEN_ALWAYS, _O_WRONLY | _O_APPEND},
        [LEYOS_READ_WRITE] = {GENERIC_READ | GENERIC_WRITE, OPEN_ALWAYS, _O_RDWR},
    };
    if (mode < LEYOS_READ || mode > LEYOS_READ_WRITE) {
        errno = EINVAL;
        return -1;
    }
    wchar_t *wide = leyos_wide(path);
    if (!wide) return -1;
    SECURITY_ATTRIBUTES attributes = {sizeof(attributes), NULL, FALSE};
    PSECURITY_DESCRIPTOR descriptor = NULL;
    if (owner_only) {
        // Protected from inherited entries: full control for the owner and SYSTEM, nobody else.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;;FA;;;OW)(A;;FA;;;SY)", SDDL_REVISION_1,
                                                                  &descriptor, NULL)) {
            leyos_set_errno(GetLastError());
            free(wide);
            return -1;
        }
        attributes.lpSecurityDescriptor = descriptor;
    }
    HANDLE handle = CreateFileW(wide, modes[mode].access, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                &attributes, modes[mode].disposition, FILE_ATTRIBUTE_NORMAL, NULL);
    DWORD error = GetLastError();
    free(wide);
    if (descriptor) LocalFree(descriptor);
    if (handle == INVALID_HANDLE_VALUE) {
        leyos_set_errno(error);
        return -1;
    }
    int fd = _open_osfhandle((intptr_t)handle, modes[mode].flags | _O_BINARY | _O_NOINHERIT);
    if (fd < 0) CloseHandle(handle);
    return fd;
}

static HANDLE handle_of(int fd) {
    intptr_t handle = fd >= 0 ? _get_osfhandle(fd) : -1;
    if (handle == -1 || handle == -2) {
        errno = EBADF;
        return INVALID_HANDLE_VALUE;
    }
    return (HANDLE)handle;
}

// ReadFile and WriteFile rather than _read and _write, which hold the descriptor's lock for as long
// as a pipe keeps them waiting and would make a _close on another thread wait too.
int64_t leyos_read(int fd, void *buffer, size_t count) {
    HANDLE handle = handle_of(fd);
    if (handle == INVALID_HANDLE_VALUE) return -1;
    DWORD got = 0;
    if (ReadFile(handle, buffer, count > INT_MAX ? INT_MAX : (DWORD)count, &got, NULL)) return got;
    DWORD error = GetLastError();
    if (error == ERROR_BROKEN_PIPE || error == ERROR_HANDLE_EOF) return 0;
    leyos_set_errno(error);
    return -1;
}

int64_t leyos_write(int fd, const void *buffer, size_t count) {
    HANDLE handle = handle_of(fd);
    if (handle == INVALID_HANDLE_VALUE) return -1;
    DWORD want = count > INT_MAX ? INT_MAX : (DWORD)count;
    if (want == 0) return 0;
    for (;;) {
        DWORD wrote = 0;
        if (!WriteFile(handle, buffer, want, &wrote, NULL)) {
            leyos_set_errno(GetLastError());
            return -1;
        }
        if (wrote > 0) return wrote;
        // A non-blocking pipe takes nothing when the write is larger than its free space, so
        // smaller writes are tried until one fits or a page does not.
        if (want <= 4096) {
            errno = EAGAIN;
            return -1;
        }
        want /= 2;
    }
}

int leyos_close(int fd) { return _close(fd); }

int leyos_sync(int fd) { return _commit(fd); }

int leyos_rewind(int fd) { return _lseeki64(fd, 0, SEEK_SET) == 0 ? 0 : -1; }

int leyos_truncate(int fd) {
    int error = _chsize_s(fd, 0);
    if (error) errno = error;
    return error ? -1 : 0;
}

static OVERLAPPED lock_range(void) {
    OVERLAPPED range;
    memset(&range, 0, sizeof(range));
    range.OffsetHigh = 0x7FFFFFFF;
    return range;
}

int leyos_lock(int fd) {
    HANDLE handle = handle_of(fd);
    if (handle == INVALID_HANDLE_VALUE) return -1;
    OVERLAPPED range = lock_range();
    if (LockFileEx(handle, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, 1, 0, &range)) return 0;
    DWORD error = GetLastError();
    if (error == ERROR_LOCK_VIOLATION || error == ERROR_IO_PENDING) return 1;
    leyos_set_errno(error);
    return -1;
}

int leyos_unlock(int fd) {
    HANDLE handle = handle_of(fd);
    if (handle == INVALID_HANDLE_VALUE) return -1;
    OVERLAPPED range = lock_range();
    return UnlockFileEx(handle, 0, 1, 0, &range) ? 0 : -1;
}

int leyos_replace(const char *from, const char *to) {
    wchar_t *wide_from = leyos_wide(from);
    wchar_t *wide_to = wide_from ? leyos_wide(to) : NULL;
    BOOL moved = FALSE;
    DWORD error = 0;
    // A reader that opened the target without sharing delete holds it for as long as one read.
    for (int attempt = 0; wide_to && !moved && attempt < 50; attempt++) {
        if (attempt) Sleep(10);
        moved = MoveFileExW(wide_from, wide_to, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
        error = GetLastError();
        if (error != ERROR_ACCESS_DENIED && error != ERROR_SHARING_VIOLATION) break;
    }
    if (wide_to && !moved) leyos_set_errno(error);
    free(wide_from);
    free(wide_to);
    return moved ? 0 : -1;
}

int leyos_unlink(const char *path) {
    wchar_t *wide = leyos_wide(path);
    if (!wide) return -1;
    BOOL gone = DeleteFileW(wide);
    if (!gone) leyos_set_errno(GetLastError());
    free(wide);
    return gone ? 0 : -1;
}

int leyos_stat(const char *path, uint64_t *size) {
    wchar_t *wide = leyos_wide(path);
    if (!wide) return -1;
    WIN32_FILE_ATTRIBUTE_DATA data;
    BOOL found = GetFileAttributesExW(wide, GetFileExInfoStandard, &data);
    DWORD error = GetLastError();
    int device = 0;
    if (found && !(data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) {
        // NUL, CON and named pipes answer as files; only a disk file can be read twice.
        HANDLE handle = CreateFileW(wide, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                    NULL, OPEN_EXISTING, 0, NULL);
        if (handle != INVALID_HANDLE_VALUE) {
            LARGE_INTEGER length;
            device = GetFileType(handle) != FILE_TYPE_DISK;
            // Through a symbolic link the attributes are the link's own, whose size is zero.
            if (!device && GetFileSizeEx(handle, &length)) {
                data.nFileSizeHigh = (DWORD)length.HighPart;
                data.nFileSizeLow = length.LowPart;
            }
            CloseHandle(handle);
        }
    }
    free(wide);
    if (!found) {
        leyos_set_errno(error);
        return -1;
    }
    if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || device) return 1;
    *size = ((uint64_t)data.nFileSizeHigh << 32) | data.nFileSizeLow;
    return 0;
}

int leyos_redirect(int fd, int target) {
    if (_dup2(fd, target) != 0) return -1;
    if (target == 1 || target == 2) {
        // The C runtime moves the standard handle only for a console program.
        SetStdHandle(target == 1 ? STD_OUTPUT_HANDLE : STD_ERROR_HANDLE, (HANDLE)_get_osfhandle(target));
    }
    return 0;
}

int leyos_set_nonblocking(int fd) {
    HANDLE handle = handle_of(fd);
    if (handle == INVALID_HANDLE_VALUE) return -1;
    DWORD mode = PIPE_READMODE_BYTE | PIPE_NOWAIT;
    if (SetNamedPipeHandleState(handle, &mode, NULL, NULL)) return 0;
    leyos_set_errno(GetLastError());
    return -1;
}

#endif // _WIN32
