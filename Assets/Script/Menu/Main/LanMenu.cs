using System.Net;
using System.Net.Sockets;
using YARG.Menu.Persistent;
using YARG.Netplay;
using YARG.Settings;

namespace YARG.Menu.Main
{
    /// <summary>
    /// The main menu's LAN dialog: host a room, join one by IP, or leave.
    /// </summary>
    public static class LanMenu
    {
        public static void Show()
        {
            var dialog = DialogManager.Instance.ShowList(StatusText());

            switch (NetplayManager.Mode)
            {
                case NetplayMode.Off:
                    dialog.AddListButton("Host a room", () => NetplayManager.SetMode(NetplayMode.Host));
                    dialog.AddListButton("Join a room...", ShowJoin, closeOnClick: false);
                    break;
                case NetplayMode.Host:
                    dialog.AddListButton("Close the room", () => NetplayManager.SetMode(NetplayMode.Off));
                    break;
                case NetplayMode.Client:
                    dialog.AddListButton("Leave the room", () => NetplayManager.SetMode(NetplayMode.Off));
                    break;
            }
        }

        private static string StatusText()
        {
            string ip = SettingsManager.Settings.NetplayHostIP.Value;
            int peers = NetplayManager.ConnectedPeers;

            return NetplayManager.Mode switch
            {
                NetplayMode.Host   => $"LAN: hosting on {NetplayManager.LocalAddresses()} ({peers} connected)",
                NetplayMode.Client => peers > 0 ? $"LAN: connected to {ip}" : $"LAN: connecting to {ip}...",
                _                  => "LAN Multiplayer",
            };
        }

        private static void ShowJoin()
        {
            DialogManager.Instance.ClearDialog();

            var dialog = DialogManager.Instance.ShowRenameDialog("Host IP address", text =>
            {
                string ip = text.Trim();
                if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                {
                    ToastManager.ToastError("LAN: invalid IP address (example: 192.168.0.10)");
                    return;
                }

                SettingsManager.Settings.NetplayHostIP.Value = ip;
                NetplayManager.SetMode(NetplayMode.Client);
            });
            dialog.SetText(SettingsManager.Settings.NetplayHostIP.Value);
        }
    }
}
