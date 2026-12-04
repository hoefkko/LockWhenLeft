using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace LockWhenLeft;

/// <summary>
///     The Wi-Fi networks this PC is connected to right now.
/// </summary>
/// <param name="ConnectedSsids">Names of the connected Wi-Fi networks; empty when none.</param>
/// <param name="AccessDenied">True when a Wi-Fi adapter is connected but its network name could not be read.</param>
public sealed record WifiStatus(IReadOnlyList<string> ConnectedSsids, bool AccessDenied);

/// <summary>
///     Reads the names of the connected Wi-Fi networks.
///     <para>
///         The SSID comes from the native WLAN API (wlanapi.dll). Since Windows 11 24H2 that API only reveals the
///         SSID when location access for desktop apps is on; otherwise the name of the Windows network profile on
///         the Wi-Fi adapter is used, read through the Network List Manager. Windows names that profile after the
///         SSID.
///     </para>
/// </summary>
public static class WifiNetworks
{
    private const int ErrorSuccess = 0;
    private const int ErrorAccessDenied = 5;
    private const uint WlanClientVersion2 = 2;
    private const int WlanInterfaceStateConnected = 1;
    private const int WlanIntfOpcodeCurrentConnection = 7;

    // Offsets in the native structures (wlanapi.h / windot11.h).
    private const int InterfaceListHeaderSize = 8; // WLAN_INTERFACE_INFO_LIST: dwNumberOfItems + dwIndex
    private const int InterfaceInfoSize = 532; // WLAN_INTERFACE_INFO: GUID (16) + WCHAR[256] (512) + isState (4)
    private const int InterfaceInfoStateOffset = 528;
    private const int ConnectionSsidOffset = 520; // WLAN_CONNECTION_ATTRIBUTES: isState (4) + mode (4) + WCHAR[256] (512)
    private const int MaxSsidLength = 32; // DOT11_SSID: ULONG uSSIDLength + UCHAR ucSSID[32]

    public static WifiStatus GetStatus()
    {
        var ssids = new List<string>();
        var hiddenAdapters = new List<Guid>();
        var client = IntPtr.Zero;
        var interfaceList = IntPtr.Zero;

        try
        {
            // Fails when the WLAN AutoConfig service is not running (e.g. a desktop without Wi-Fi).
            if (WlanOpenHandle(WlanClientVersion2, IntPtr.Zero, out _, out client) != ErrorSuccess)
                return new WifiStatus(ssids, false);

            if (WlanEnumInterfaces(client, IntPtr.Zero, out interfaceList) != ErrorSuccess)
                return new WifiStatus(ssids, false);

            var count = Marshal.ReadInt32(interfaceList);
            for (var i = 0; i < count; i++)
            {
                var item = interfaceList + InterfaceListHeaderSize + i * InterfaceInfoSize;
                if (Marshal.ReadInt32(item, InterfaceInfoStateOffset) != WlanInterfaceStateConnected)
                    continue;

                var interfaceGuid = Marshal.PtrToStructure<Guid>(item);
                var ssid = QuerySsid(client, interfaceGuid);
                if (ssid != null)
                    ssids.Add(ssid);
                else
                    hiddenAdapters.Add(interfaceGuid);
            }
        }
        catch (DllNotFoundException)
        {
            // wlanapi.dll is absent on Windows editions without the Wireless LAN service.
        }
        finally
        {
            if (interfaceList != IntPtr.Zero) WlanFreeMemory(interfaceList);
            if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero);
        }

        var accessDenied = false;
        if (hiddenAdapters.Count > 0)
        {
            var profileNames = GetNetworkProfileNames(hiddenAdapters);
            ssids.AddRange(profileNames);
            accessDenied = profileNames.Count == 0;
        }

        return new WifiStatus(ssids.Distinct().ToList(), accessDenied);
    }

    /// <summary>
    ///     The SSID the interface is connected to, or null when Windows does not reveal it.
    /// </summary>
    private static string? QuerySsid(IntPtr client, Guid interfaceGuid)
    {
        var result = WlanQueryInterface(client, ref interfaceGuid, WlanIntfOpcodeCurrentConnection,
            IntPtr.Zero, out _, out var data, out _);
        if (result != ErrorSuccess || data == IntPtr.Zero)
        {
            if (result != ErrorAccessDenied)
                System.Diagnostics.Debug.WriteLine($"WlanQueryInterface failed with error {result}");
            return null;
        }

        try
        {
            var length = Math.Clamp(Marshal.ReadInt32(data, ConnectionSsidOffset), 0, MaxSsidLength);
            var bytes = new byte[length];
            Marshal.Copy(data + ConnectionSsidOffset + 4, bytes, 0, length);
            var ssid = Encoding.UTF8.GetString(bytes);
            return ssid.Length > 0 ? ssid : null;
        }
        finally
        {
            WlanFreeMemory(data);
        }
    }

    /// <summary>
    ///     Names of the connected Windows network profiles on the given adapters.
    /// </summary>
    private static List<string> GetNetworkProfileNames(ICollection<Guid> adapterIds)
    {
        var names = new List<string>();
        try
        {
            var manager = (INetworkListManager) new NetworkListManager();
            var connections = manager.GetNetworkConnections();
            while (true)
            {
                uint fetched = 0;
                if (connections.Next(1, out var connection, ref fetched) != 0 || fetched == 0 || connection == null)
                    break;

                if (!connection.IsConnected || !adapterIds.Contains(connection.GetAdapterId()))
                    continue;

                var name = connection.GetNetwork().GetName();
                if (!string.IsNullOrEmpty(name))
                    names.Add(name);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            System.Diagnostics.Debug.WriteLine($"Network List Manager unavailable: {ex.Message}");
        }

        return names;
    }

    #region Native WLAN API

    [DllImport("wlanapi.dll")]
    private static extern int WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion,
        out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern int WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern int WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int opCode,
        IntPtr pReserved, out int pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    #endregion

    #region Network List Manager (netlistmgr.h); only the vtable slots up to the last method used are declared

    [ComImport]
    [Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")]
    private class NetworkListManager
    {
    }

    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNetworks(int flags);

        [return: MarshalAs(UnmanagedType.Interface)]
        INetwork GetNetwork(Guid networkId);

        [return: MarshalAs(UnmanagedType.Interface)]
        IEnumNetworkConnections GetNetworkConnections();
    }

    [ComImport]
    [Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        [return: MarshalAs(UnmanagedType.Interface)]
        object GetNewEnum();

        [PreserveSig]
        int Next(uint celt, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection? connection,
            ref uint fetched);
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        [return: MarshalAs(UnmanagedType.Interface)]
        INetwork GetNetwork();

        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        int GetConnectivity();

        Guid GetConnectionId();

        Guid GetAdapterId();
    }

    [ComImport]
    [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetName();
    }

    #endregion
}
