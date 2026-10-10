#if DEBUG
using System.Collections.Generic;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── Scenario input timeline (DEBUG BUILDS ONLY) ──────────────────────────
    //
    // Declarative per-role input script: time-keyed movement segments plus
    // button taps. Poll(t) produces the InputState for elapsed scenario time
    // t; AutoTest scenarios hand Poll to InputCapture.ScriptedInputProvider so
    // the bytes flow through the IDENTICAL pipeline human input travels
    // (capture -> relay -> remote injection -> sim -> authoritative correction).
    //
    // EDGE SPACING RULE (ROADMAP F1 step 1 / scout-B H18): the host replays
    // queued edge-frames ONE per frame (queue bounded 8, drop-oldest), so a
    // tap's press and release are emitted in ADJACENT polls and two taps of
    // the same button must be >= 2 ticks apart. The builder enforces ordering;
    // Tap() spaces release exactly one poll after press by construction.
    internal sealed class ScenarioTimeline
    {
        public struct MoveSegment
        {
            public float StartTime;
            public float EndTime;
            public Vector2 Vector;
            public MoveSegment(float s, float e, Vector2 v) { StartTime = s; EndTime = e; Vector = v; }
        }

        private readonly List<MoveSegment> _moves = new List<MoveSegment>();
        private readonly List<float> _tapTimes = new List<float>();
        private readonly List<string> _tapButtons = new List<string>();

        // Held movement between [start,end). Later segments win while overlapping.
        public ScenarioTimeline Move(float start, float end, Vector2 dir)
        {
            if (end <= start) throw new System.ArgumentException("Move segment end must exceed start");
            _moves.Add(new MoveSegment(start, end, dir.sqrMagnitude > 0f ? dir.normalized : Vector2.zero));
            return this;
        }

        // One-shot edge: pressed at `time`, released on the NEXT poll (>= 1 sim
        // frame later). Times must be added in increasing order per builder call.
        public ScenarioTimeline Tap(float time, string button)
        {
            _tapTimes.Add(time);
            _tapButtons.Add(button);
            return this;
        }

        // Build the state for elapsed time t with tick interval dt (both >= 0).
        // Before the first move/tap this yields a neutral state (all zeros) so
        // an always-on provider is inert until the scripted window opens.
        public InputState Poll(float t, float dt)
        {
            var state = new InputState();
            bool moved = false;
            for (int i = 0; i < _moves.Count; i++)
            {
                var m = _moves[i];
                if (t >= m.StartTime && t < m.EndTime)
                {
                    state.MoveVector = m.Vector;
                    CoverageProbe.Hit("F1.timeline.move-active");
                    moved = true;
                }
            }
            if (!moved && _moves.Count > 0) CoverageProbe.Hit("F1.timeline.idle");

            for (int i = 0; i < _tapTimes.Count; i++)
            {
                float tt = _tapTimes[i];
                string btn = _tapButtons[i];
                if (t >= tt && t < tt + dt)
                {
                    state.PressedButtons.Add(btn);
                    state.HeldButtons.Add(btn);
                    CoverageProbe.Hit("F1.timeline.tap-edge");
                }
                else if (t >= tt + dt && t < tt + 2f * dt)
                {
                    state.ReleasedButtons.Add(btn);
                }
            }
            return state;
        }
    }
}
#endif
