using UnityEngine;
using UnityEngine.UI;

namespace WolMultiplayer.UI
{
    internal static class DuoCursor
    {
        private static bool _owned, _visible, _imageEnabled;
        private static Image? _image;
        internal static void Tick()
        {
            bool overlay = Devices.AssignedInput.PanelOpen || TitleScreenPatch.PanelActive || SessionPanel.Expanded;
            if (overlay)
            {
                if (!_owned)
                {
                    _owned = true; _visible = Cursor.visible;
                }
                // First-run device setup can precede creation of the game's cursor.
                if (_image == null && ChaosMouseCursor.Instance != null)
                {
                    _image = ChaosMouseCursor.Instance.GetComponentInChildren<Image>(true);
                    _imageEnabled = _image != null && _image.enabled;
                    _visible = ChaosMouseCursor.Instance.customCursorDisabled && !ChaosMouseCursor.Instance.Hidden;
                }
                // The system pointer is composited above IMGUI. The game's canvas cursor is below it.
                Cursor.visible = true;
                if (_image != null) _image.enabled = false;
            }
            else if (_owned)
            {
                _owned = false; Cursor.visible = _visible;
                if (_image != null) _image.enabled = _imageEnabled && !ChaosMouseCursor.Instance.Hidden;
                _image = null;
            }
        }
    }
}
