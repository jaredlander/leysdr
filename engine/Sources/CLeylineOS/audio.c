// SPDX-License-Identifier: GPL-3.0-or-later

// System audio output through waveOut, which every Windows version has and which converts the
// channel's rate to the device's itself, as AVAudioEngine does on the Mac.

#ifdef _WIN32

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmsystem.h>
#include <mmreg.h>
#include <mmddk.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "internal.h"
#include "leyline_os.h"

#ifndef WAVE_FORMAT_IEEE_FLOAT
#define WAVE_FORMAT_IEEE_FLOAT 3
#endif
#ifndef DRV_QUERYFUNCTIONINSTANCEID
#define DRV_QUERYFUNCTIONINSTANCEID (DRV_RESERVED + 17)
#define DRV_QUERYFUNCTIONINSTANCEIDSIZE (DRV_RESERVED + 18)
#endif

/** Five buffers of 20 ms: enough to ride out a late wake-up, and 100 ms behind the radio at most. */
#define BUFFERS 5
#define BUFFERS_PER_SECOND 50

struct leyos_wave_out {
    HWAVEOUT device;
    HANDLE thread, ready;
    volatile LONG stopping;
    leyos_wave_fill fill;
    void *context;
    uint32_t frames;
    WAVEHDR headers[BUFFERS];
    float *samples;
};

static DWORD WINAPI audio_thread(void *parameter) {
    leyos_wave_out *out = parameter;
    leyos_raise_thread();
    while (!out->stopping) {
        for (int i = 0; i < BUFFERS && !out->stopping; i++) {
            WAVEHDR *header = &out->headers[i];
            if (header->dwFlags & WHDR_INQUEUE) continue;
            out->fill(out->context, (float *)header->lpData, out->frames);
            // A device that has gone away refuses the write; the buffer is offered again next time
            // round, and the ring drops what nobody plays.
            waveOutWrite(out->device, header, sizeof(*header));
        }
        WaitForSingleObject(out->ready, 100);
    }
    return 0;
}

/** The waveOut index whose endpoint id or name is `wanted`, or the default device. */
static UINT device_index(const char *wanted) {
    wchar_t *name = wanted && *wanted ? leyos_wide(wanted) : NULL;
    UINT found = WAVE_MAPPER;
    for (UINT i = 0; name && found == WAVE_MAPPER && i < waveOutGetNumDevs(); i++) {
        WAVEOUTCAPSW caps;
        wchar_t endpoint[512] = {0};
        size_t bytes = 0;
        HWAVEOUT id = (HWAVEOUT)(UINT_PTR)i;
        if (waveOutMessage(id, DRV_QUERYFUNCTIONINSTANCEIDSIZE, (DWORD_PTR)&bytes, 0) == MMSYSERR_NOERROR &&
            bytes <= sizeof(endpoint) - sizeof(wchar_t)) {
            waveOutMessage(id, DRV_QUERYFUNCTIONINSTANCEID, (DWORD_PTR)endpoint, bytes);
        }
        if (_wcsicmp(endpoint, name) == 0) found = i;
        // waveOut cuts names at 31 characters, so a longer one matches on what is left of it.
        if (waveOutGetDevCapsW(i, &caps, sizeof(caps)) == MMSYSERR_NOERROR && caps.szPname[0] &&
            _wcsnicmp(caps.szPname, name, wcslen(caps.szPname)) == 0) {
            found = i;
        }
    }
    free(name);
    return found;
}

leyos_wave_out *leyos_wave_out_open(uint32_t rate, const char *device, leyos_wave_fill fill, void *context,
                                    char *error, size_t capacity) {
    leyos_wave_out *out = calloc(1, sizeof(*out));
    if (out) {
        out->fill = fill;
        out->context = context;
        out->frames = rate / BUFFERS_PER_SECOND ? rate / BUFFERS_PER_SECOND : 1;
        out->samples = calloc((size_t)out->frames * BUFFERS, sizeof(float));
        out->ready = CreateEventW(NULL, FALSE, FALSE, NULL);
    }
    if (!out || !out->samples || !out->ready) {
        snprintf(error, capacity, "out of memory");
        leyos_wave_out_close(out);
        return NULL;
    }
    WAVEFORMATEX format;
    memset(&format, 0, sizeof(format));
    format.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
    format.nChannels = 1;
    format.nSamplesPerSec = rate;
    format.wBitsPerSample = 32;
    format.nBlockAlign = sizeof(float);
    format.nAvgBytesPerSec = rate * (DWORD)sizeof(float);
    MMRESULT result = waveOutOpen(&out->device, device_index(device), &format, (DWORD_PTR)out->ready, 0, CALLBACK_EVENT);
    if (result != MMSYSERR_NOERROR) {
        wchar_t text[MAXERRORLENGTH] = {0};
        out->device = NULL;
        waveOutGetErrorTextW(result, text, MAXERRORLENGTH);
        if (!text[0] || !WideCharToMultiByte(CP_UTF8, 0, text, -1, error, (int)capacity, NULL, NULL)) {
            snprintf(error, capacity, "waveOut error %u", result);
        }
        leyos_wave_out_close(out);
        return NULL;
    }
    for (int i = 0; i < BUFFERS; i++) {
        out->headers[i].lpData = (LPSTR)(out->samples + (size_t)out->frames * (size_t)i);
        out->headers[i].dwBufferLength = out->frames * (DWORD)sizeof(float);
        waveOutPrepareHeader(out->device, &out->headers[i], sizeof(WAVEHDR));
    }
    out->thread = CreateThread(NULL, 0, audio_thread, out, 0, NULL);
    if (!out->thread) {
        snprintf(error, capacity, "cannot start the audio thread");
        leyos_wave_out_close(out);
        return NULL;
    }
    return out;
}

void leyos_wave_out_close(leyos_wave_out *out) {
    if (!out) return;
    InterlockedExchange(&out->stopping, 1);
    if (out->thread) {
        SetEvent(out->ready);
        WaitForSingleObject(out->thread, INFINITE);
        CloseHandle(out->thread);
    }
    if (out->device) {
        waveOutReset(out->device);
        for (int i = 0; i < BUFFERS; i++) {
            if (out->headers[i].dwFlags & WHDR_PREPARED) waveOutUnprepareHeader(out->device, &out->headers[i], sizeof(WAVEHDR));
        }
        waveOutClose(out->device);
    }
    if (out->ready) CloseHandle(out->ready);
    free(out->samples);
    free(out);
}

#endif // _WIN32
