using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Menu.MusicLibrary;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.Netplay;
using YARG.Settings;

namespace YARG.Menu.Main
{
    public class MainMenu : MonoBehaviour
    {
        private static bool _antiPiracyDialogShown;

        [SerializeField]
        private TextMeshProUGUI _versionText;

        // In a LAN room Quickplay becomes "Return to Lobby" + how many players are choosing songs
        private TextMeshProUGUI _quickplayText;
        private TextMeshProUGUI _lanText;
        private string          _quickplayLabel;
        private Image           _lobbyIcon;
        private TextMeshProUGUI _lobbyCount;
        private bool            _shownInRoom;
        private int             _shownCount = -1;

        private void Start()
        {
            _versionText.text = GlobalVariables.Instance.CurrentVersion;

            AddLanButton();

            // Show the anti-piracy dialog if it hasn't been shown already
            // Also only show it once per game launch
            if (!_antiPiracyDialogShown && SettingsManager.Settings.ShowAntiPiracyDialog)
            {
                DialogManager.Instance.ShowOneTimeMessage(
                    "Menu.Dialog.AntiPiracy",
                    () =>
                    {
                        SettingsManager.Settings.ShowAntiPiracyDialog = false;
                        SettingsManager.SaveSettings();
                    });

                _antiPiracyDialogShown = true;
            }

            if (SettingsMenu.ConsumeOpenOnNextMenuLoad())
            {
                SettingsMenu.Instance.gameObject.SetActive(true);
            }
        }

        private void OnEnable()
        {
            _shownCount = -1; // refresh the Quickplay / Return to Lobby label
            // Set navigation scheme
            Navigator.Instance.PushScheme(new NavigationScheme(new()
            {
                NavigationScheme.Entry.NavigateSelect,
                NavigationScheme.Entry.NavigateUp,
                NavigationScheme.Entry.NavigateDown,
                new NavigationScheme.Entry(MenuAction.Select, "Menu.Main.GoToCurrentlyPlaying", CurrentlyPlaying)
            }, true));
        }

        private void OnDisable()
        {
            Navigator.Instance?.PopScheme();
        }

        public void CurrentlyPlaying()
        {
            MusicLibraryMenu.RequestGoToCurrentlyPlaying(MusicPlayer.NowPlaying);
            QuickPlay();
        }

        // The LAN entry is cloned from Quickplay at runtime so the menu prefab stays untouched
        private void AddLanButton()
        {
            var quickplay = GetComponentsInChildren<NavigatableButton>(true)
                .FirstOrDefault(b => b.name == "Quickplay");
            if (quickplay == null)
            {
                YargLogger.LogWarning("LAN: Quickplay button not found, can't add the LAN button");
                return;
            }

            _quickplayText = quickplay.GetComponentInChildren<TextMeshProUGUI>(true);
            _quickplayLabel = _quickplayText != null ? _quickplayText.text : null;

            var lan = Instantiate(quickplay, quickplay.transform.parent);
            lan.name = "LAN";
            lan.transform.SetSiblingIndex(quickplay.transform.GetSiblingIndex() + 1);
            lan.ReplaceOnClickEvent(LanMenu.OnButton);

            if (lan.TryGetComponent<Button>(out var unityButton))
            {
                for (int i = 0; i < unityButton.onClick.GetPersistentEventCount(); i++)
                {
                    unityButton.onClick.SetPersistentListenerState(i, UnityEventCallState.Off);
                }
            }

            _lanText = lan.GetComponentInChildren<TextMeshProUGUI>(true);
            if (_lanText != null)
            {
                _lanText.text = "LAN";
            }

            var group = quickplay.NavigationGroup;
            if (group != null)
            {
                group.InsertNavigatable(group.IndexOf(quickplay) + 1, lan);
            }
        }

        private void Update()
        {
            if (_quickplayText == null) return;

            bool inRoom = NetplayManager.InRoom;
            int count = NetplayManager.PlayersInLibrary;
            if (_lobbyCount != null) _lobbyCount.color = _quickplayText.color; // follows the selection highlight
            if (inRoom == _shownInRoom && count == _shownCount) return;

            _shownInRoom = inRoom;
            _shownCount = count;
            _quickplayText.text = inRoom ? "Return to Lobby" : _quickplayLabel;
            if (_lanText != null) _lanText.text = inRoom ? "Exit Online" : "LAN";

            if (inRoom && _lobbyCount == null)
            {
                _lobbyIcon = NetplayManager.AddIcon(_quickplayText.transform, NetplayManager.PersonIcon, 0);
                var countObject = new GameObject("LobbyCount", typeof(RectTransform));
                countObject.transform.SetParent(_quickplayText.transform, false);
                _lobbyCount = countObject.AddComponent<TextMeshProUGUI>();
                _lobbyCount.font = _quickplayText.font;
                _lobbyCount.fontSharedMaterial = _quickplayText.fontSharedMaterial;
                _lobbyCount.alignment = TextAlignmentOptions.MidlineLeft;
                _lobbyCount.raycastTarget = false;
            }

            if (_lobbyCount == null) return;
            if (_lobbyIcon != null) _lobbyIcon.gameObject.SetActive(inRoom);
            _lobbyCount.gameObject.SetActive(inRoom);
            if (!inRoom) return;

            // Place the icon and the count right after the label
            _quickplayText.ForceMeshUpdate();
            var bounds = _quickplayText.textBounds;
            float size = _quickplayText.fontSize;
            float x = bounds.max.x + size * 0.5f;
            if (_lobbyIcon != null)
            {
                var icon = _lobbyIcon.rectTransform;
                icon.anchorMin = icon.anchorMax = new Vector2(0.5f, 0.5f);
                icon.sizeDelta = new Vector2(size, size);
                icon.localPosition = new Vector3(x + size / 2, bounds.center.y);
                x += size * 1.25f;
            }

            var countRect = _lobbyCount.rectTransform;
            countRect.anchorMin = countRect.anchorMax = new Vector2(0.5f, 0.5f);
            countRect.pivot = new Vector2(0, 0.5f);
            countRect.sizeDelta = new Vector2(size * 4, size * 1.5f);
            countRect.localPosition = new Vector3(x, bounds.center.y);
            _lobbyCount.fontSize = size;
            _lobbyCount.text = _lobbyIcon != null ? count.ToString() : $"({count} choosing songs)";
        }

        public void QuickPlay()
        {
            var menu = MenuManager.Instance.PushMenu(MenuManager.Menu.MusicLibrary, false);

            MusicLibraryMenu.LibraryMode = MusicLibraryMode.QuickPlay;

            menu.gameObject.SetActive(true);
        }

        public void Practice()
        {
            var menu = MenuManager.Instance.PushMenu(MenuManager.Menu.MusicLibrary, false);

            MusicLibraryMenu.LibraryMode = MusicLibraryMode.Practice;

            menu.gameObject.SetActive(true);
        }

        public void Profiles()
        {
            MenuManager.Instance.PushMenu(MenuManager.Menu.ProfileList);
        }

        public void Replays()
        {
            MenuManager.Instance.PushMenu(MenuManager.Menu.History);
        }

        public void Credits()
        {
            MenuManager.Instance.PushMenu(MenuManager.Menu.Credits);
        }

        public void Settings()
        {
            SettingsMenu.Instance.gameObject.SetActive(true);
        }

        public void Exit()
        {
#if UNITY_EDITOR

            UnityEditor.EditorApplication.isPlaying = false;

#else
			Application.Quit();

#endif
        }

        public void OpenDiscord()
        {
            Application.OpenURL("https://discord.gg/sqpu4R552r");
        }

        public void OpenTwitter()
        {
            Application.OpenURL("https://twitter.com/YARGGame");
        }

        public void OpenGithub()
        {
            Application.OpenURL("https://github.com/YARC-Official/YARG");
        }
    }
}
