// SPDX-License-Identifier: GPL-3.0-or-later

// The Win32 calls the engine needs that Foundation does not wrap, in C because much of the Windows
// API is macros Swift cannot import (docs/design/windows.md, "The operating system layer").
// Nothing is declared on the other platforms, where Swift calls POSIX directly; the callers are
// EngineCore's OSFile, OSSocket and WaveOutSink and LeylineServer's ProgramHandle and SignalWatcher.
//
// Paths and strings are UTF-8. File descriptors are the C runtime's, so `errno` reports a failure.

#ifndef LEYLINE_OS_H
#define LEYLINE_OS_H

#ifdef _WIN32

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// MARK: Files

enum leyos_open_mode {
    LEYOS_READ = 0,
    LEYOS_TRUNCATE = 1,
    LEYOS_APPEND = 2,
    LEYOS_READ_WRITE = 3,
};

/** Opens a file in binary mode, not inherited by children and sharing delete, as POSIX does. All
 *  modes but LEYOS_READ create it. `owner_only` creates it readable by its owner and the system. */
int leyos_open(const char *path, int mode, int owner_only);
int64_t leyos_read(int fd, void *buffer, size_t count);
/** Returns -1 with errno EAGAIN when `fd` is a full non-blocking pipe. */
int64_t leyos_write(int fd, const void *buffer, size_t count);
int leyos_close(int fd);
int leyos_sync(int fd);
int leyos_rewind(int fd);
int leyos_truncate(int fd);
/** 0 when locked, 1 when another holder has it, -1 with errno otherwise. The lock covers one byte
 *  far past the end, because a locked range on Windows cannot be read by anyone else. */
int leyos_lock(int fd);
int leyos_unlock(int fd);
/** Renames over an existing file, retrying briefly while a reader has it open. */
int leyos_replace(const char *from, const char *to);
int leyos_unlink(const char *path);
/** 0 and the size for a regular file, 1 for anything else that exists, -1 with errno if absent. */
int leyos_stat(const char *path, uint64_t *size);
/** Points `target` (1 or 2, and the matching standard handle) at `fd`. */
int leyos_redirect(int fd, int target);

// MARK: This process

/** The running executable's path, resolved. Returns its length, or 0. */
size_t leyos_executable_path(char *buffer, size_t capacity);
int64_t leyos_wall_clock_ns(void);
/** Asks for 1 ms timer resolution, which playback and scan pacing sleep by. */
void leyos_fine_timers(void);
/** Raises the calling thread for real-time DSP and audio. */
void leyos_raise_thread(void);
/** Names the calling thread for debuggers and profilers. */
void leyos_name_thread(const char *name);
/** Calls `handler` from another thread whenever the process is asked to stop: Ctrl-C, Ctrl-Break,
 *  the console closing, or the event `Local\leylined-stop-<pid>` being set, which is how `ley
 *  daemon stop` asks. Returns 0 when the event exists. */
int leyos_on_stop(void (*handler)(void));

// MARK: Child programs

typedef struct leyos_child leyos_child;

typedef struct {
    leyos_child *child;
    int64_t pid;
    int input;  /**< write end of the child's stdin; non-blocking when asked for later */
    int output; /**< read end of its stdout, or -1 when it shares ours */
    int errors; /**< read end of its stderr, or -1 when it shares ours */
} leyos_spawned;

/** Starts `executable` with `argv` quoted by the C runtime's rules, or with `command_line` as it
 *  stands when that is given. `environment` is `NAME=value` strings, or NULL to inherit ours. The
 *  child inherits its own three streams and no other handle, and dies with this process. Returns
 *  0, or the Windows error. */
uint32_t leyos_spawn(const char *executable, const char *const *argv, size_t argc,
                     const char *command_line, const char *directory,
                     const char *const *environment, size_t environment_count,
                     int share_output, leyos_spawned *out);
/** Waits up to `milliseconds` (UINT32_MAX for ever); 1 and the status when it has exited. */
int leyos_child_wait(leyos_child *child, uint32_t milliseconds, int32_t *status);
void leyos_child_kill(leyos_child *child);
/** Closes our handles on it. Not the pipes, and not while another thread waits on it. */
void leyos_child_free(leyos_child *child);
/** Makes writes to a pipe return EAGAIN instead of waiting for room. */
int leyos_set_nonblocking(int fd);

/** What Windows says about an error code, without its trailing line break. */
size_t leyos_error_text(uint32_t code, char *buffer, size_t capacity);

// MARK: Sockets

/** Connects a TCP socket within `seconds`, which is also its receive timeout. -1 with a reason. */
int32_t leyos_tcp_connect(const char *host, uint16_t port, int32_t seconds, char *error, size_t capacity);
/** Bytes received, 0 at the end, -1 with the reason in `leyos_socket_error`. */
int64_t leyos_socket_recv(int32_t socket, void *buffer, size_t count);
int64_t leyos_socket_send(int32_t socket, const void *buffer, size_t count);
uint32_t leyos_socket_error(void);
void leyos_socket_shutdown(int32_t socket);
void leyos_socket_close(int32_t socket);
/** Whether something accepts connections on the Unix socket at `path`. */
int leyos_unix_socket_is_live(const char *path);

// MARK: Audio

typedef struct leyos_wave_out leyos_wave_out;
/** Fills `frames` mono samples. Called from the audio thread; must not block. */
typedef void (*leyos_wave_fill)(void *context, float *samples, uint32_t frames);

/** Plays mono float32 at `rate` on the device whose endpoint id or name is `device`, or on the
 *  default one when that is NULL or unknown. NULL with a reason when no device opens. */
leyos_wave_out *leyos_wave_out_open(uint32_t rate, const char *device, leyos_wave_fill fill, void *context,
                                    char *error, size_t capacity);
/** Stops the audio thread, waits for it and closes the device. */
void leyos_wave_out_close(leyos_wave_out *out);

#ifdef __cplusplus
}
#endif

#endif // _WIN32
#endif // LEYLINE_OS_H
