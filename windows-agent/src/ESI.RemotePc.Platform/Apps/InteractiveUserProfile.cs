using System.Runtime.InteropServices;
using System.Security.Principal;
using Esi.Platform.Native;
using Microsoft.Win32;

namespace Esi.Platform.Apps;

/// <summary>
/// Resolves user-scoped environment variables (%LOCALAPPDATA%, %APPDATA%, %USERPROFILE%)
/// against the profile of the user signed in at the console.
/// <para>
/// The agent service runs as LocalSystem, whose own profile is
/// <c>C:\Windows\system32\config\systemprofile</c>. Expanding these variables with the
/// service's environment sent every per-user install (VS Code, Discord, Telegram, Spotify)
/// looking under systemprofile, so the app catalog reported them as missing executables,
/// and the default file sandbox roots pointed at folders that do not exist for the person
/// using the PC.
/// </para>
/// </summary>
public static class InteractiveUserProfile
{
    /// <summary>
    /// The console user's profile directory, or null when nobody is signed in or the
    /// account cannot be resolved.
    /// </summary>
    public static string? TryGetProfileDirectory()
    {
        try
        {
            var sessionId = KERNEL32.WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFF)
                return null;

            // WTSUserName == 5
            if (!USER32.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, 5, out var buffer, out _))
                return null;

            string? name;
            try
            {
                name = Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    USER32.WTSFreeMemory(buffer);
            }

            if (string.IsNullOrWhiteSpace(name))
                return null;

            var sid = ((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value;
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            return key?.GetValue("ProfileImagePath") as string;
        }
        catch (SystemException)
        {
            // Unknown account, deleted profile, domain unreachable: the caller falls back.
            return null;
        }
    }

    /// <summary>Expands <paramref name="value"/> against the console user's profile.</summary>
    public static string Expand(string value) => ExpandWithProfile(value, TryGetProfileDirectory());

    /// <summary>
    /// Expands <paramref name="value"/> against an explicit profile directory. Split out so
    /// it can be tested without depending on who is signed in to the machine running the tests.
    /// </summary>
    public static string ExpandWithProfile(string value, string? profileDirectory)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%'))
            return value;

        if (!string.IsNullOrEmpty(profileDirectory))
        {
            value = ReplaceToken(value, "%LOCALAPPDATA%", Path.Combine(profileDirectory, "AppData", "Local"));
            value = ReplaceToken(value, "%APPDATA%", Path.Combine(profileDirectory, "AppData", "Roaming"));
            value = ReplaceToken(value, "%USERPROFILE%", profileDirectory);
        }

        return Environment.ExpandEnvironmentVariables(value);
    }

    private static string ReplaceToken(string value, string token, string replacement) =>
        value.Replace(token, replacement, StringComparison.OrdinalIgnoreCase);
}
