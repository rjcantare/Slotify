using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using RentalServer.Core.Backups;
using RentalServer.Core.Mqtt;
using RentalServer.Core.Persistence;

namespace RentalServer.Engine;

/// <summary>
/// UI-free helpers for the server's environment: appsettings, LAN address,
/// backup options and the running exe's version. Moved out of MainWindow so
/// the server host (and later the web UI) can use them without WPF.
/// </summary>
internal static class ServerEnvironment
{
    public static string FormatUtc(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    public static bool HasBackupTodayUtc(string backupRootPath)
    {
        if (!Directory.Exists(backupRootPath))
        {
            return false;
        }

        var prefix = $"backup-{DateTimeOffset.UtcNow:yyyyMMdd}";
        return Directory
            .EnumerateDirectories(backupRootPath, $"{prefix}*", SearchOption.TopDirectoryOnly)
            .Any(directory => File.Exists(Path.Combine(directory, "manifest.json")));
    }

    public static ServerBackupOptions CreateBackupOptions(string databasePath, string reason)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var databaseDirectory = Path.GetDirectoryName(databasePath) ?? Environment.CurrentDirectory;
        var mediaDirectory = Path.Combine(databaseDirectory, "media");

        return new ServerBackupOptions(
            DatabasePath: databasePath,
            BackupRootPath: RentalDatabase.GetDefaultBackupRootPath())
        {
            Reason = reason,
            RetentionCount = 14,
            ConfigFilePaths = new[]
            {
                Path.Combine(baseDirectory, "appsettings.json"),
                Path.Combine(baseDirectory, "appsettings.Local.json"),
                // Closing time setting (owner-set, small). Phone pairings are
                // left out on purpose: phones re-pair after a restore.
                Path.Combine(databaseDirectory, "closing-hours.json")
            },
            AssetDirectoryPaths = new[]
            {
                mediaDirectory
            },
            OffMachineCopyRootPath = GetOffMachineBackupTarget()
        };
    }

    public static string? GetOffMachineBackupTarget()
    {
        var target = Environment.GetEnvironmentVariable("RENTAL_BACKUP_COPY_TARGET");
        return string.IsNullOrWhiteSpace(target) ? null : target.Trim();
    }


    // Returns the running EXE's stamped FileVersion and whether the manifest's
    // published version is strictly newer. System.Version handles 3-vs-4-part
    // and double-digit segments correctly (1.0.10 > 1.0.2), unlike string
    // comparison. If the running version cannot be determined (no Version
    // resource, default 0.0.0.0), we treat the published as "newer" so an
    // operator can still install manually.
    public static (string Current, bool PublishedIsNewer) CompareWithRunningVersion(string published)
    {
        Version? currentParsed = null;
        string currentDisplay = "unknown";
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            var raw = info.FileVersion;
            if (!string.IsNullOrWhiteSpace(raw) && Version.TryParse(raw, out var v))
            {
                if (!(v.Major == 0 && v.Minor == 0 && v.Build <= 0 && v.Revision <= 0))
                {
                    currentParsed = v;
                    currentDisplay = v.ToString();
                }
            }
        }
        if (!Version.TryParse(published, out var pv))
            return (currentDisplay, false);
        if (currentParsed is null)
            return (currentDisplay, true);
        var normPv = new Version(pv.Major, pv.Minor, Math.Max(pv.Build, 0), Math.Max(pv.Revision, 0));
        var normCv = new Version(currentParsed.Major, currentParsed.Minor, Math.Max(currentParsed.Build, 0), Math.Max(currentParsed.Revision, 0));
        return (currentDisplay, normPv > normCv);
    }

    // Running EXE FileVersion (set at publish via /p:Version), for the header
    // version indicator. "unknown" on a dev build with no stamped version.
    public static string GetRunningVersionDisplay()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var raw = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).FileVersion;
                if (!string.IsNullOrWhiteSpace(raw)) return raw;
            }
        }
        catch { /* fall through to unknown */ }
        return "unknown";
    }

    // Enumerates candidate adapters + their IPv4s for startup diagnostics —
    // on a multi-homed host this is what an operator needs to see to explain
    // why one NIC got chosen over another (or to justify setting
    // advertiseHost explicitly).
    public static List<string> DescribeCandidateAdapters()
    {
        var lines = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var ipProps = ni.GetIPProperties();
            var hasGateway = ipProps.GatewayAddresses.Count > 0;
            var ipv4s = ipProps.UnicastAddresses
                .Where(ip => ip.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip.Address))
                .Select(ip => ip.Address.ToString());

            foreach (var ipv4 in ipv4s)
            {
                lines.Add($"{ni.Name} ({ni.Description}) -> {ipv4} [gateway={hasGateway}]");
            }
        }
        return lines;
    }

    public static string? GetLanIpAddress()
    {
        // Adapter names/descriptions that identify virtual NICs we never want
        // to advertise (Hyper-V/vEthernet/VMware/VirtualBox hosts show up as
        // "Up" with a real-looking IPv4, but they aren't the LAN path).
        string[] virtualAdapterMarkers = { "Hyper-V", "vEthernet", "VMware", "VirtualBox", "Loopback" };

        var noGatewayFallback = new List<string>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            // Skip loopback, tunnel, and virtual adapters.
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or
                NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            if (virtualAdapterMarkers.Any(marker =>
                    ni.Name.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var ipProps = ni.GetIPProperties();
            var hasGateway = ipProps.GatewayAddresses.Count > 0;

            foreach (var ip in ipProps.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(ip.Address))
                {
                    continue;
                }

                // Skip APIPA (link-local 169.254.x.x) — a DHCP failure
                // address, never the real LAN route.
                var octets = ip.Address.GetAddressBytes();
                if (octets.Length == 4 && octets[0] == 169 && octets[1] == 254)
                {
                    continue;
                }

                // Prefer an adapter with a default gateway — that's the real
                // LAN route on a multi-homed host. Stash gateway-less
                // candidates as a fallback in case nothing has a gateway.
                if (hasGateway)
                {
                    return ip.Address.ToString();
                }

                noGatewayFallback.Add(ip.Address.ToString());
            }
        }

        return noGatewayFallback.Count > 0 ? noGatewayFallback[0] : null;
    }

    public static ServerMqttConfig LoadServerMqttConfig()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(path))
        {
            return new ServerMqttConfig();
        }

        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        return new ServerMqttConfig
        {
            Host = ReadStringProperty(root, "host", "127.0.0.1"),
            Port = ReadInt32Property(root, "port", 1883),
            Username = ReadOptionalStringProperty(root, "username"),
            Password = ReadOptionalStringProperty(root, "password"),
            AdvertiseHost = ReadOptionalStringProperty(root, "advertiseHost")
        };

        static string ReadStringProperty(JsonElement root, string prop, string defaultValue)
        {
            if (root.TryGetProperty("broker", out var broker) &&
                broker.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                return el.GetString() ?? defaultValue;
            }
            return defaultValue;
        }

        static int ReadInt32Property(JsonElement root, string prop, int defaultValue)
        {
            if (root.TryGetProperty("broker", out var broker) &&
                broker.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetInt32(out var val))
            {
                return val;
            }
            return defaultValue;
        }

        static string? ReadOptionalStringProperty(JsonElement root, string prop)
        {
            if (root.TryGetProperty("broker", out var broker) &&
                broker.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            return null;
        }
    }
}
