//  This file is part of OpenVPN UI.
//  Copyright 2011 ESP Technologies Ltd.
//
//  OpenVPN UI is free software: you can redistribute it and/or modify
//  it under the terms of the GNU General Public License as published by
//  the Free Software Foundation, either version 3 of the License, or
//  (at your option) any later version.
//
//  OpenVPN UI is distributed in the hope that it will be useful,
//  but WITHOUT ANY WARRANTY; without even the implied warranty of
//  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//  GNU General Public License for more details.
//
//  You should have received a copy of the GNU General Public License
//  along with OpenVPN UI.  If not, see <http://www.gnu.org/licenses/>.

using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Esp.Tools.OpenVPN.EventLog;

namespace Esp.Tools.OpenVPN.Hosting.Device
{
    /// <summary>
    ///     Removes VPN addresses which an earlier openvpn.exe left behind on an unused
    ///     "OpenVPN Data Channel Offload" adapter.
    ///     When openvpn.exe is killed, or the service stops, the address it assigned stays on the
    ///     adapter. The next connection usually picks a different adapter, and Windows then refuses
    ///     to assign the same address a second time ("netsh ... set address" fails with error 1), so
    ///     the connection dies with "Exiting due to fatal error".
    /// </summary>
    internal static class StaleAddressCleaner
    {
        private const string AdapterDescription = "OpenVPN Data Channel Offload";
        private const int NetshTimeoutMs = 10000;

        private static readonly object _lock = new object();

        // Number of connections which have started openvpn.exe but are not yet connected. While this
        // is non-zero an adapter can be "down" and still hold an address which is about to be used.
        private static int _connecting;

        /// <summary>
        ///     Call just before openvpn.exe configures an adapter. Stale addresses are only removed
        ///     when no other connection is in the middle of connecting.
        /// </summary>
        public static void BeginConnecting(bool pRemoveStaleAddresses)
        {
            lock (_lock)
            {
                if (pRemoveStaleAddresses && _connecting == 0)
                    RemoveStaleAddresses();
                _connecting++;
            }
        }

        /// <summary>Call once the connection is up, or openvpn.exe has exited.</summary>
        public static void EndConnecting()
        {
            lock (_lock)
            {
                if (_connecting > 0)
                    _connecting--;
            }
        }

        private static void RemoveStaleAddresses()
        {
            try
            {
                var unused = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(pX => pX.Description.StartsWith(AdapterDescription, StringComparison.OrdinalIgnoreCase)
                                 && pX.OperationalStatus != OperationalStatus.Up);

                foreach (var adapter in unused)
                {
                    var properties = adapter.GetIPProperties();
                    var index = properties.GetIPv4Properties().Index;
                    foreach (var address in properties.UnicastAddresses
                                 .Select(pX => pX.Address)
                                 .Where(pX => pX.AddressFamily == AddressFamily.InterNetwork)
                                 .Where(pX => !pX.ToString().StartsWith("169.254.")))
                        DeleteAddress(index, address.ToString(), adapter.Description);
                }
            }
            catch (Exception ex)
            {
                // Never let the clean-up stop a connection attempt.
                EventLogHelper.LogEvent("Error removing stale VPN addresses: " + ex.Message);
            }
        }

        private static void DeleteAddress(int pInterfaceIndex, string pAddress, string pAdapter)
        {
            using (var process = new Process
                   {
                       StartInfo =
                       {
                           FileName = Environment.GetFolderPath(Environment.SpecialFolder.System) + @"\netsh.exe",
                           Arguments = "interface ipv4 delete address " + pInterfaceIndex + " " + pAddress +
                                       " store=active",
                           UseShellExecute = false,
                           CreateNoWindow = true
                       }
                   })
            {
                process.Start();
                if (!process.WaitForExit(NetshTimeoutMs))
                {
                    process.Kill();
                    EventLogHelper.LogEvent("Timed out removing stale address " + pAddress + " from " + pAdapter);
                }
                else if (process.ExitCode != 0)
                {
                    EventLogHelper.LogEvent("Could not remove stale address " + pAddress + " from " + pAdapter +
                                            " (netsh exit code " + process.ExitCode + ")");
                }
            }
        }
    }
}
