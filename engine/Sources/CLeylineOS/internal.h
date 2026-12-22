// SPDX-License-Identifier: GPL-3.0-or-later

#ifndef LEYLINE_OS_INTERNAL_H
#define LEYLINE_OS_INTERNAL_H

#include <wchar.h>

/** `text` as UTF-16 for the W functions; free() it. NULL with errno when it is not UTF-8. */
wchar_t *leyos_wide(const char *text);

/** Sets errno from a Windows error code. */
void leyos_set_errno(unsigned long code);

#endif
