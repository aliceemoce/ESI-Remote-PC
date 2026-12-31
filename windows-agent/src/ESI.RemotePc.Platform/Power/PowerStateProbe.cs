using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Esi.Platform.Native;
using Microsoft.Extensions.Logging;

namespace Esi.Platform.Power;

/// <summary>
/// Probes for what the machine can actually do, using only documented mechanisms.
/// </summary>
public static class PowerStateProbe
{
    private static ILogger? _log;

    public static void AttachLogger(ILogger log) => _log = log;

    /// <summary>
    /// Reads the machine's power capabilities through the locale-independent Win32 API. The
    /// previous implementation grepped <c>powercfg /availablesleepstates</c> for English
    /// words ("Standby", "Hibernate"), so on a Chinese or any other localized Windows the
    /// output ("待机 (S3)", "休眠") never matched and the agent reported both as unsupported
    /// on a machine where S3 plainly works. The returned bytes are SYSTEM_POWER_CAPABILITIES;
    /// only the fixed leading BOOLEAN fields are read, so the buffer is oversized on purpose
    /// to stay valid across Windows versions that append fields.
    /// </summary>
    private static byte[]? ReadPowerCapabilities()
    {
        try
        {
            var buffer = new byte[256];
            if (GetPwrCapabilities(buffer))
                return buffer;
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "GetPwrCapabilities could not be called");
        }
        return null;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities([Out] byte[] capabilities);

    // Offsets into SYSTEM_POWER_CAPABILITIES (winnt.h): leading fields are BOOLEAN (1 byte).
    private const int CapSystemS1 = 3;
    private const int CapSystemS2 = 4;
    private const int CapSystemS3 = 5;
    private const int CapSystemS4 = 6;
    private const int CapHiberFilePresent = 8;
    private const int CapAoAc = 20;

    /// <summary>
    /// Whether hibernation (S4) is available. <c>SetSuspendState(TRUE, …)</c> fails on any
    /// SKU where hibernate has been disabled, which since Windows 8 is the default on
    /// many editions and is definitely the case after <c>powercfg /h off</c> (no
    /// hiberfil.sys). Uses the Win32 capability probe first, falling back to parsing
    /// <c>powercfg /availablesleepstates</c> in a locale-tolerant way.
    /// </summary>
    public static bool SupportsHibernate()
    {
        var caps = ReadPowerCapabilities();
        if (caps is not null)
            return caps[CapSystemS4] != 0 && caps[CapHiberFilePresent] != 0;

        return GetAvailableStates().Any(line => line.Contains("Hibernate", StringComparison.OrdinalIgnoreCase)
                                             || line.Contains("休眠"));
    }

    /// <summary>
    /// Whether suspend (S1/S2/S3) or Modern Standby (S0 low power idle) is available.
    /// </summary>
    public static bool SupportsSleep()
    {
        var caps = ReadPowerCapabilities();
        if (caps is not null)
        {
            return caps[CapSystemS1] != 0 || caps[CapSystemS2] != 0
                || caps[CapSystemS3] != 0 || caps[CapAoAc] != 0;
        }

        return GetAvailableStates().Any(line => line.Contains("Standby", StringComparison.OrdinalIgnoreCase)
                                             || line.Contains("待机"));
    }

    /// <summary>
    /// Lines describing states that are actually available, from
    /// <c>powercfg /availablesleepstates</c>. Powercfg prints an "available" section first
    /// and a "not available" section after a second header line ending in ':' (localized
    /// wording differs), so only the text before that second header is returned.
    /// </summary>
    private static IEnumerable<string> GetAvailableStates()
    {
        var lines = RunPowerCfg("/availablesleepstates")
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        var inAvailableSection = false;
        foreach (var line in lines)
        {
            var isHeader = line.EndsWith(':') || line.EndsWith('：');
            if (isHeader)
            {
                if (line.Contains("not available", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("没有以下")
                    || line.Contains("不可用"))
                    yield break; // reached the "not available" section
                inAvailableSection = true;
                continue;
            }
            if (inAvailableSection)
                yield return line;
        }
    }

    /// <summary>
    /// Fast Startup ("hiberboot"). If enabled, a Windows <em>restart</em> is actually a
    /// hybrid shutdown + boot, which leaves the NIC in a state that cannot be woken by a
    /// magic packet. The agent surfaces this so the UI can warn the user.
    /// </summary>
    public static bool IsHiberbootEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager\Power");
            if (key?.GetValue("HiberbootEnabled") is int enabled)
                return enabled == 1;
        }
        catch
        {
            // Non-fatal.
        }

        // powercfg /a also reports "Hybrid Boot" support; fall back to the power scheme hint.
        return false;
    }

    /// <summary>GUID of the active power scheme from <c>powercfg /getactivescheme</c>.</summary>
    public static string? GetActivePowerSchemeGuid()
    {
        var output = RunPowerCfg("/getactivescheme").FirstOrDefault();
        if (output is null)
            return null;

        // e.g. Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
        var start = output.IndexOf(':');
        if (start < 0)
            return null;
        var guid = output[(start + 1)..].Trim();
        return Guid.TryParse(guid, out var g) ? g.ToString("D") : null;
    }

    /// <summary>Human-readable name of the active power scheme.</summary>
    public static string? GetActivePowerSchemeName()
    {
        var output = RunPowerCfg("/getactivescheme").FirstOrDefault();
        if (output is null)
            return null;

        var open = output.IndexOf('(');
        var close = output.IndexOf(')');
        if (open >= 0 && close > open)
            return output[(open + 1)..close].Trim();

        return null;
    }

    /// <summary>Guids of every power scheme present on the machine.</summary>
    public static List<string> GetAvailablePowerSchemeGuids()
        => GetPowerSchemes().Select(s => s.Guid).Where(g => !string.IsNullOrEmpty(g)).ToList();

    public static List<(string Guid, string Name)> GetPowerSchemes()
    {
        var schemes = new List<(string, string)>();

        foreach (var line in RunPowerCfg("/list"))
        {
            // e.g. 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
            var open = line.IndexOf('(');
            var close = line.IndexOf(')');
            if (open < 0 || close <= open)
                continue;

            var guidPart = line[..open].Trim();
            var name = line[(open + 1)..close].Trim();

            if (Guid.TryParse(guidPart, out var guid))
                schemes.Add((guid.ToString("D"), name));
        }

        return schemes;
    }

    /// <summary>
    /// Switches the active power plan. Uses <c>powercfg /setactive</c> rather than
    /// <c>PowerSetActiveScheme</c> because it is the documented CLI surface, requires no
    /// extra P/Invoke, and works identically from a service.
    /// </summary>
    public static bool SetActivePowerScheme(string guid)
    {
        if (!Guid.TryParse(guid, out _))
            return false;

        var (exit, _) = RunPowerCfgCapture($"/setactive {guid}");
        return exit == 0;
    }

    /// <summary>Adapters that Windows reports as armed for Wake-on-LAN.</summary>
    public static List<(string Name, string Mac)> GetWakeArmedAdapters()
    {
        var result = new List<(string, string)>();
        foreach (var line in RunPowerCfg("/devicequery", "wake_armed"))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            result.Add((line.Trim(), ""));
        }
        return result;
    }

    /// <summary>Enables Wake-on-LAN for a device. <c>powercfg /deviceenablewake "&lt;name&gt;"</c>.</summary>
    public static bool EnableWakeForDevice(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return false;

        var (exit, _) = RunPowerCfgCapture($"/deviceenablewake \"{deviceName}\"");
        return exit == 0;
    }

    /// <summary>The sleep states this machine exposes, e.g. "Standby (S3)" or "Standby (S0 Low Power Idle)".</summary>
    public static List<string> GetAvailableSleepStates() => RunPowerCfg("/availablesleepstates")
        .Where(l => !string.IsNullOrWhiteSpace(l))
        .Select(l => l.Trim())
        .ToList();

    /// <summary>
    /// Diagnostic description of what last woke this machine, from <c>powercfg /lastwake</c>.
    /// Returns <c>null</c> when the information is unavailable.
    /// </summary>
    public static string? GetLastBootState()
    {
        var first = RunPowerCfg("/lastwake").FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    // -----------------------------------------------------------------------------

    private static IEnumerable<string> RunPowerCfg(string prefix, params string[] args)
        => RunPowerCfgCapture(Format(prefix, args)).Output;

    private static (int ExitCode, List<string> Output) RunPowerCfgCapture(string arguments)
    {
        var output = new List<string>();
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return (-1, output);

            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);

            output.AddRange(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim('\r')));
            if (proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
                _log?.LogDebug("powercfg {Args} returned {Exit}: {Err}", arguments, proc.ExitCode, stderr.Trim());

            return (proc.ExitCode, output.Where(l => !string.IsNullOrWhiteSpace(l)).ToList());
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "powercfg {Args} could not be started", arguments);
            return (-1, output);
        }
    }

    private static string Format(string prefix, string[] args)
        => args.Length == 0 ? prefix : prefix + " " + string.Join(' ', args);
}
