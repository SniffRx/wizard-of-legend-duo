#if DEBUG
using System.Text;
using UnityEngine;

namespace WolMultiplayer.AutoTest
{
    // ── On-screen debug markers (DEBUG BUILDS ONLY) ──────────────────────────
    //
    // Deterministic visual tags for window-capture evidence: one status line
    // (scenario/role/phase) plus a world-space label per spawned player
    // ("s<slot> x,y"). Window PNGs captured by the harness then carry the same
    // numbers the scenario logs, which makes frames diffable and lets
    // displacement be judged visually, not only numerically (ROADMAP F1 step 4;
    // F9's animation checks consume this later).
    internal static class DebugMarkers
    {
        private static MarkerComponent? _component;

        // Pushed by the scenario every tick; rendered by the component.
        internal static string StatusText = "";

        // Idempotent: safe to call from scenario construction on both roles.
        internal static void Ensure(string scenario, string role)
        {
            if (_component != null) return;
            var go = new GameObject("WolAutoTestMarkers");
            Object.DontDestroyOnLoad(go);
            _component = go.AddComponent<MarkerComponent>();
            _component.Scenario = scenario;
            _component.Role = role;
            CoverageProbe.Hit("F1.markers.spawned");
        }

        private sealed class MarkerComponent : MonoBehaviour
        {
            internal string Scenario = "";
            internal string Role = "";
            private GUIStyle? _style;
            private bool _drewAnyLabel;

            private static readonly Color[] SlotColors =
            {
                new Color(1f, 0.85f, 0.30f),   // s0 gold
                new Color(0.40f, 0.90f, 1f),   // s1 cyan
                new Color(0.45f, 1f, 0.45f),   // s2 green
                new Color(1f, 0.55f, 0.85f),   // s3 pink
            };

            private void OnGUI()
            {
                if (_style == null)
                {
                    _style = new GUIStyle { fontSize = 14, alignment = TextAnchor.UpperLeft };
                    _style.normal.textColor = Color.white;
                }

                string line = "[AUTOTEST] " + Scenario + " role=" + Role + "  " + StatusText;
                GUI.color = new Color(0f, 0f, 0f, 0.85f);
                GUI.Label(new Rect(11, 11, 900, 24), line, _style);
                GUI.color = Color.white;
                GUI.Label(new Rect(10, 10, 900, 24), line, _style);

                var players = GameController.playerScripts;
                if (players == null) return;
                var cam = Camera.main;
                var sb = new StringBuilder();
                bool drewThisFrame = false;
                for (int i = 0; i < players.Length; i++)
                {
                    var p = players[i];
                    if (p == null) continue;
                    Vector3 wp = p.transform.position;
                    sb.Length = 0;
                    sb.Append('s').Append(i).Append(" (")
                      .Append(wp.x.ToString("F1")).Append(", ")
                      .Append(wp.y.ToString("F1")).Append(')');
                    string label = sb.ToString();
                    Vector3 sp = cam != null ? cam.WorldToScreenPoint(wp) : Vector3.zero;
                    var rect = sp.z > 0f
                        ? new Rect(sp.x - 40f, Screen.height - sp.y - 34f, 220, 22)
                        : new Rect(60 + i * 150, 40, 220, 22); // off-camera fallback: stack top-left
                    DrawLabel(rect, label, i);
                    drewThisFrame = true;
                }
                if (drewThisFrame && !_drewAnyLabel)
                {
                    _drewAnyLabel = true;
                    CoverageProbe.Hit("F1.markers.rendered");
                }
            }

            private void DrawLabel(Rect r, string text, int slot)
            {
                Color c = slot >= 0 && slot < SlotColors.Length ? SlotColors[slot] : Color.white;
                GUI.color = new Color(0f, 0f, 0f, 0.9f);
                GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), text, _style);
                GUI.color = c;
                GUI.Label(r, text, _style);
                GUI.color = Color.white;
            }
        }
    }
}
#endif
