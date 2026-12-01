using UnityEngine;
using YARG.Menu.Navigation;
using YARG.Netplay;

namespace YARG.Gameplay.HUD
{
    public class SetlistPause : GenericPause
    {
        [SerializeField]
        private GameObject _skipObject;

        protected override void OnEnable()
        {
            base.OnEnable();

            // Disable skip option if this is the last song
            bool hasNext = NetplayManager.InSession
                ? NetplayManager.HasNextSong
                : GlobalVariables.State.ShowIndex < GlobalVariables.State.ShowSongs.Count - 1;
            if (!hasNext && _skipObject.activeSelf)
            {
                _skipObject.SetActive(false);
                var navigationGroup = GetComponentInChildren<NavigationGroup>();
                navigationGroup.RemoveNavigatable(_skipObject.GetComponent<NavigatableBehaviour>());
            }
        }

        public void Skip()
        {
            PauseMenuManager.Skip();
        }
    }
}