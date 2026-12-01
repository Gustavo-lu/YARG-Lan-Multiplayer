using System.Net;
using Cysharp.Threading.Tasks;
using System.Net.Sockets;
using YARG.Menu.Dialogs;
using YARG.Menu.Persistent;
using YARG.Netplay;
using YARG.Settings;

namespace YARG.Menu.Main
{
    /// <summary>
    /// The main menu's LAN dialog: host a room, join one found on the network (or by IP), or leave.
    /// </summary>
    public static class LanMenu
    {
        private static ListDialog _dialog;

        static LanMenu()
        {
            // A room showed up while the dialog is open: list it
            NetplayManager.HostsChanged += () =>
            {
                if (_dialog == null || NetplayManager.Mode != NetplayMode.Off) return;

                DialogManager.Instance.ClearDialog();
                Show();
            };
        }

        /// <summary>The main menu button: "LAN" opens this dialog, "Exit Online" (in a room) leaves the room.</summary>
        public static void OnButton()
        {
            if (NetplayManager.InRoom)
            {
                NetplayManager.SetMode(NetplayMode.Off);
                ToastManager.ToastInformation("LAN: you left the room");
                return;
            }

            Show();
        }

        public static void Show()
        {
            var dialog = _dialog = DialogManager.Instance.ShowList(StatusText());

            switch (NetplayManager.Mode)
            {
                case NetplayMode.Off:
                    dialog.AddListButton($"Nickname: {NetplayManager.Nickname ?? "(not set)"}  - edit",
                        () => AskNickname(null), closeOnClick: false);
                    dialog.AddListButton("Host a room", () => WithNickname(() =>
                    {
                        NetplayManager.SetMode(NetplayMode.Host);
                        NetplayManager.OpenLibrary();
                    }), closeOnClick: false);
                    foreach (var (ip, name) in NetplayManager.FoundHosts)
                    {
                        dialog.AddListButton($"Join {name}'s room ({ip})", () => WithNickname(() => Join(ip)),
                            closeOnClick: false);
                    }
                    dialog.AddListButton("Join by IP...", () => WithNickname(ShowJoin), closeOnClick: false);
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
                _                  => NetplayManager.FoundHosts.Count > 0
                    ? "LAN Multiplayer"
                    : "LAN Multiplayer (looking for rooms...)",
            };
        }

        // Asks for the nickname first if it was never set
        private static void WithNickname(System.Action action)
        {
            if (NetplayManager.Nickname != null)
            {
                DialogManager.Instance.ClearDialog();
                action();
            }
            else
            {
                AskNickname(action);
            }
        }

        // then == null: just edit it and come back to this dialog
        private static void AskNickname(System.Action then)
        {
            DialogManager.Instance.ClearDialog();

            var dialog = DialogManager.Instance.ShowRenameDialog("Your nickname (other players see it)", text =>
            {
                string nick = text.Trim();
                if (nick.Length == 0) return;
                if (nick.Length > 24) nick = nick[..24];
                NetplayManager.Nickname = nick;
                ToastManager.ToastSuccess($"LAN: nickname set to {nick}");

                // The rename dialog closes right after this callback: open the next thing on the next frame
                UniTask.Void(async () =>
                {
                    await UniTask.Yield();
                    if (then != null) then();
                    else Show();
                });
            });
            dialog.SetText(NetplayManager.Nickname ?? "");
        }

        private static void Join(string ip)
        {
            SettingsManager.Settings.NetplayHostIP.Value = ip;
            NetplayManager.SetMode(NetplayMode.Client);
            NetplayManager.OpenLibrary();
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

                Join(ip);
            });
            dialog.SetText(SettingsManager.Settings.NetplayHostIP.Value);
        }
    }
}
