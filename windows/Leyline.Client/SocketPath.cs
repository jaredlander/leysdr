// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace Leyline.Client;

/// <summary>Where the daemon listens, by the rule <c>ley</c> and <c>leylined</c> apply, so the three
/// agree without configuration (docs/design/windows.md, "Where things are").</summary>
public static partial class SocketPath
{
    public static string Default() => Default(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());

    internal static string Default(Func<string, string?> env, bool windows)
    {
        if (env("LEYLINE_SOCKET") is { Length: > 0 } set)
        {
            return set;
        }
        if (windows)
        {
            var local = env("LOCALAPPDATA") is { Length: > 0 } dir
                ? dir
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return local + @"\Leyline\leyline.sock";
        }
        return env("XDG_RUNTIME_DIR") is { Length: > 0 } run ? run + "/leyline.sock" : $"/tmp/leyline-{UserId()}.sock";
    }

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint UserId();
}
