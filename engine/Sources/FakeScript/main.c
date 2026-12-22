// SPDX-License-Identifier: GPL-3.0-or-later

// Windows starts only .exe files, so a test that writes a shell script to stand in for a program
// also puts a copy of this beside it: `<name>.exe` runs `<name>.sh` with the shell Git for Windows
// brings, with the same arguments, streams and environment. Elsewhere the script starts itself.

#ifdef _WIN32

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <wchar.h>

#define ROOM 32768

int main(void) {
    static wchar_t own[ROOM], shell[ROOM], line[ROOM];
    DWORD n = GetModuleFileNameW(NULL, own, ROOM);
    if (n < 4 || n >= ROOM) return 126;
    own[n - 4] = 0; // ".exe"
    if (!SearchPathW(NULL, L"sh.exe", NULL, ROOM, shell, NULL)) {
        wcscpy(shell, L"C:\\Program Files\\Git\\bin\\sh.exe");
    }
    // The arguments keep the quoting they came with: only the program's name is replaced.
    const wchar_t *rest = GetCommandLineW();
    int quoted = 0;
    while (*rest && (quoted || (*rest != L' ' && *rest != L'\t'))) {
        if (*rest == L'"') quoted = !quoted;
        rest++;
    }
    if (_snwprintf(line, ROOM - 1, L"\"%ls\" \"%ls.sh\"%ls", shell, own, rest) < 0) return 126;
    STARTUPINFOW start = {.cb = sizeof(start)};
    PROCESS_INFORMATION process;
    if (!CreateProcessW(shell, line, NULL, NULL, TRUE, 0, NULL, NULL, &start, &process)) {
        fprintf(stderr, "cannot start sh.exe (error %lu); the tests need Git for Windows\n", GetLastError());
        return 127;
    }
    // A copy of the input's end held here would keep the writer's pipe open after the script goes.
    CloseHandle(GetStdHandle(STD_INPUT_HANDLE));
    DWORD status = 1;
    WaitForSingleObject(process.hProcess, INFINITE);
    GetExitCodeProcess(process.hProcess, &status);
    return (int)status;
}

#else

int main(void) { return 126; }

#endif
