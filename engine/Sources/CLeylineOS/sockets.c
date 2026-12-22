// SPDX-License-Identifier: GPL-3.0-or-later

// The rtl_tcp client's TCP socket and the probe for a live daemon, on Winsock.

#ifdef _WIN32

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <limits.h>
#include <stdio.h>
#include <string.h>

#include "leyline_os.h"

#ifdef _MSC_VER
#pragma comment(lib, "ws2_32")
#endif

// <afunix.h>, which older SDKs and mingw lack.
struct unix_address {
    ADDRESS_FAMILY family;
    char path[108];
};

static BOOL CALLBACK start_winsock(PINIT_ONCE once, void *parameter, void **context) {
    WSADATA data;
    (void)once, (void)parameter, (void)context;
    return WSAStartup(MAKEWORD(2, 2), &data) == 0;
}

static void ensure_winsock(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&once, start_winsock, NULL, NULL);
}

// Windows handles, sockets included, fit in 32 bits.
static SOCKET socket_of(int32_t socket) { return (SOCKET)(uint32_t)socket; }

static SOCKET new_socket(int family, int type, int protocol) {
    return WSASocketW(family, type, protocol, NULL, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
}

int32_t leyos_tcp_connect(const char *host, uint16_t port, int32_t seconds, char *error, size_t capacity) {
    struct addrinfo hints, *found = NULL;
    char service[8];
    ensure_winsock();
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    snprintf(service, sizeof(service), "%u", port);
    int failure = getaddrinfo(host, service, &hints, &found);
    if (failure) {
        int start = snprintf(error, capacity, "cannot resolve %s: ", host);
        if (start > 0 && (size_t)start < capacity) leyos_error_text((uint32_t)failure, error + start, capacity - (size_t)start);
        return -1;
    }
    snprintf(error, capacity, "no addresses");
    for (struct addrinfo *at = found; at; at = at->ai_next) {
        SOCKET s = new_socket(at->ai_family, at->ai_socktype, at->ai_protocol);
        if (s == INVALID_SOCKET) {
            leyos_error_text((uint32_t)WSAGetLastError(), error, capacity);
            continue;
        }
        u_long on = 1, off = 0;
        ioctlsocket(s, FIONBIO, &on);
        int connected = connect(s, at->ai_addr, (int)at->ai_addrlen) == 0;
        if (!connected && WSAGetLastError() == WSAEWOULDBLOCK) {
            // select, not WSAPoll: older Windows never reports a refused connection to WSAPoll.
            fd_set writable, failed;
            struct timeval limit = {seconds, 0};
            FD_ZERO(&writable);
            FD_ZERO(&failed);
            FD_SET(s, &writable);
            FD_SET(s, &failed);
            if (select(0, NULL, &writable, &failed, &limit) > 0) {
                int status = 0, size = sizeof(status);
                getsockopt(s, SOL_SOCKET, SO_ERROR, (char *)&status, &size);
                connected = status == 0 && FD_ISSET(s, &writable);
                if (!connected) leyos_error_text((uint32_t)(status ? status : WSAECONNREFUSED), error, capacity);
            } else {
                snprintf(error, capacity, "connect timed out after %d s", (int)seconds);
            }
        } else if (!connected) {
            leyos_error_text((uint32_t)WSAGetLastError(), error, capacity);
        }
        if (connected) {
            DWORD milliseconds = (DWORD)seconds * 1000;
            ioctlsocket(s, FIONBIO, &off);
            setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char *)&milliseconds, sizeof(milliseconds));
            freeaddrinfo(found);
            return (int32_t)(uint32_t)s;
        }
        closesocket(s);
    }
    freeaddrinfo(found);
    return -1;
}

int64_t leyos_socket_recv(int32_t socket, void *buffer, size_t count) {
    return recv(socket_of(socket), buffer, count > INT_MAX ? INT_MAX : (int)count, 0);
}

int64_t leyos_socket_send(int32_t socket, const void *buffer, size_t count) {
    return send(socket_of(socket), buffer, count > INT_MAX ? INT_MAX : (int)count, 0);
}

uint32_t leyos_socket_error(void) { return (uint32_t)WSAGetLastError(); }

void leyos_socket_shutdown(int32_t socket) { shutdown(socket_of(socket), SD_BOTH); }

void leyos_socket_close(int32_t socket) { closesocket(socket_of(socket)); }

int leyos_unix_socket_is_live(const char *path) {
    struct unix_address address;
    size_t length = strlen(path);
    if (length >= sizeof(address.path)) return 0;
    ensure_winsock();
    SOCKET s = new_socket(AF_UNIX, SOCK_STREAM, 0);
    if (s == INVALID_SOCKET) return 0;
    memset(&address, 0, sizeof(address));
    address.family = AF_UNIX;
    memcpy(address.path, path, length);
    int live = connect(s, (const struct sockaddr *)&address, sizeof(address)) == 0;
    closesocket(s);
    return live;
}

#endif // _WIN32
