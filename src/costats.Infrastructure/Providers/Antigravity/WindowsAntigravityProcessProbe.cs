using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace costats.Infrastructure.Providers.Antigravity;

/// <summary>
/// Finds Antigravity language servers on Windows: WMI for the command line (which can carry
/// the CSRF token and port flags) and the IPv4 TCP table for the ports each process listens on.
/// </summary>
public sealed class WindowsAntigravityProcessProbe : IAntigravityProcessProbe
{
    private const string ProcessQuery =
        "SELECT ProcessId, Name, CommandLine FROM Win32_Process " +
        "WHERE Name = 'agy.exe' OR Name LIKE 'language[_]server%'";

    private readonly ILogger<WindowsAntigravityProcessProbe> _logger;

    public WindowsAntigravityProcessProbe(ILogger<WindowsAntigravityProcessProbe> logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<AntigravityProcessInfo> FindProcesses()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var candidates = QueryProcesses();
        if (candidates.Count == 0)
        {
            return [];
        }

        var portsByPid = ReadListeningPorts();
        return candidates
            .Select(c => new AntigravityProcessInfo(
                c.ProcessId,
                c.CommandLine,
                portsByPid.TryGetValue(c.ProcessId, out var ports) ? ports : []))
            .ToList();
    }

    public bool IsAntigravityProcessAlive(int processId)
    {
        try
        {
            // Windows reuses PIDs, so a stale hub file can point at an unrelated process. Check the
            // name first: HasExited needs a process handle, which a protected process denies.
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName;
            var isAntigravity = name.Equals("agy", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("antigravity", StringComparison.OrdinalIgnoreCase);
            return isAntigravity && !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private List<(int ProcessId, string? CommandLine)> QueryProcesses()
    {
        var results = new List<(int, string?)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(ProcessQuery);
            using var collection = searcher.Get();
            foreach (var item in collection)
            {
                using (item)
                {
                    var commandLine = item["CommandLine"] as string;
                    if (!AntigravityServerLocator.IsAntigravityCommandLine(commandLine))
                    {
                        continue;
                    }

                    results.Add((Convert.ToInt32(item["ProcessId"]), commandLine));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Antigravity WMI process query failed");
        }

        return results;
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidAll = 5;
    private const int MibTcpStateListen = 2;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    private Dictionary<int, List<int>> ReadListeningPorts()
    {
        var result = new Dictionary<int, List<int>>();
        var size = 0;
        var status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        if (status != ErrorInsufficientBuffer && status != 0)
        {
            _logger.LogDebug("GetExtendedTcpTable size query failed with {Status}", status);
            return result;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                status = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                if (status == ErrorInsufficientBuffer)
                {
                    continue;
                }

                if (status != 0)
                {
                    _logger.LogDebug("GetExtendedTcpTable failed with {Status}", status);
                    return result;
                }

                // MIB_TCPTABLE_OWNER_PID: DWORD count, then rows of six DWORDs
                // (state, localAddr, localPort, remoteAddr, remotePort, owningPid).
                const int rowSize = 24;
                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + (i * rowSize);
                    var state = Marshal.ReadInt32(row);
                    var localPort = NetworkPort(Marshal.ReadInt32(row + 8));
                    var remotePort = NetworkPort(Marshal.ReadInt32(row + 16));
                    var pid = Marshal.ReadInt32(row + 20);

                    // agy sockets can report a raw state of 0 instead of LISTEN; a zero remote
                    // port still marks them as listening sockets.
                    if (state != MibTcpStateListen && remotePort != 0)
                    {
                        continue;
                    }

                    if (!result.TryGetValue(pid, out var ports))
                    {
                        ports = [];
                        result[pid] = ports;
                    }

                    if (!ports.Contains(localPort))
                    {
                        ports.Add(localPort);
                    }
                }

                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return result;
    }

    private static int NetworkPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
}
