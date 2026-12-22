// SPDX-License-Identifier: GPL-3.0-or-later

// dlopen, dlsym, dlerror and pthread_once for the two driver loaders: the system's own, or on
// Windows the few lines of them the loaders use, over LoadLibraryEx.

#ifndef LEYLINE_DL_H
#define LEYLINE_DL_H

#ifndef _WIN32

#include <dlfcn.h>
#include <pthread.h>

#else

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include "leyline_os.h"

#define RTLD_LAZY 0
#define RTLD_LOCAL 0
#define pthread_once_t INIT_ONCE
#define PTHREAD_ONCE_INIT INIT_ONCE_STATIC_INIT

static DWORD leyline_dl_error;

/** Loads from the program's own directory and System32, never the current directory or PATH, so a
 *  library somebody left lying there is not picked up. A path with a directory in it also finds
 *  what it depends on beside itself. */
static inline void *dlopen(const char *name, int flags) {
    wchar_t wide[MAX_PATH * 4];
    (void)flags;
    if (!MultiByteToWideChar(CP_UTF8, 0, name, -1, wide, (int)(sizeof(wide) / sizeof(wide[0])))) {
        leyline_dl_error = GetLastError();
        return NULL;
    }
    for (wchar_t *at = wide; *at; at++) {
        if (*at == L'/') *at = L'\\';
    }
    DWORD search = LOAD_LIBRARY_SEARCH_DEFAULT_DIRS;
    if (wcschr(wide, L'\\')) search |= LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR;
    HMODULE module = LoadLibraryExW(wide, NULL, search);
    if (!module) leyline_dl_error = GetLastError();
    return (void *)module;
}

static inline void *dlsym(void *library, const char *name) { return (void *)GetProcAddress((HMODULE)library, name); }

static inline const char *dlerror(void) {
    static char text[256];
    leyos_error_text(leyline_dl_error, text, sizeof(text));
    return text;
}

static inline BOOL CALLBACK leyline_run_once(PINIT_ONCE once, void *body, void **context) {
    (void)once, (void)context;
    ((void (*)(void))body)();
    return TRUE;
}

static inline void pthread_once(pthread_once_t *once, void (*body)(void)) {
    InitOnceExecuteOnce(once, leyline_run_once, (void *)body, NULL);
}

#endif
#endif // LEYLINE_DL_H
