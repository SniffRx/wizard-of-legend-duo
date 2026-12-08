using System;
using System.Collections.Generic;

namespace WolMultiplayer.Devices
{
    internal sealed class KeyboardKeys
    {
        internal bool Connected;
        internal readonly HashSet<int> Held = new HashSet<int>();
        internal readonly HashSet<int> Pressed = new HashSet<int>();
        internal void Key(int key, bool down)
        {
            Connected = true;
            if (down) { if (Held.Add(key)) Pressed.Add(key); }
            else Held.Remove(key);
        }
        internal void Clear() { Held.Clear(); Pressed.Clear(); }
    }

    internal struct ButtonValue
    {
        internal bool Held, Down, Up;
        internal static ButtonValue Merge(bool previous, bool keyboard, bool gamepad, bool tapped)
        {
            bool held = keyboard || gamepad;
            bool down = !previous && (held || tapped);
            return new ButtonValue { Held = held, Down = down, Up = !held && (previous || down) };
        }
    }

    internal static class DuoBindings
    {
        internal const string Defaults = "Up=W;Down=S;Left=A;Right=D;Skill0=J;Skill1=Space;Skill2=K;Skill3=L;Skill4=U;Skill5=I;Interact=E;Confirm=Enter;Cancel=Backspace;Menu=Escape;EquipMenu=Tab;Map=M";
        internal static Dictionary<string, int> Parse(string text)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string entry in text.Split(';'))
            {
                string[] pair = entry.Split('=');
                if (pair.Length != 2 || pair[0].Trim().Length == 0) throw new FormatException("Use Action=Key;Action=Key bindings");
                string name = pair[1].Trim().ToUpperInvariant();
                int key;
                if (name.Length == 1 && ((name[0] >= 'A' && name[0] <= 'Z') || (name[0] >= '0' && name[0] <= '9'))) key = name[0];
                else switch (name)
                {
                    case "SPACE": key = 32; break;
                    case "ENTER": key = 13; break;
                    case "ESCAPE": key = 27; break;
                    case "BACKSPACE": key = 8; break;
                    case "TAB": key = 9; break;
                    case "UP": key = 38; break;
                    case "DOWN": key = 40; break;
                    case "LEFT": key = 37; break;
                    case "RIGHT": key = 39; break;
                    default: throw new FormatException("Unknown keyboard key: " + name);
                }
                if (result.ContainsKey(pair[0].Trim())) throw new FormatException("Duplicate action: " + pair[0]);
                result.Add(pair[0].Trim(), key);
            }
            foreach (string required in new[] { "Up", "Down", "Left", "Right", "Confirm", "Cancel", "Menu" })
                if (!result.ContainsKey(required)) throw new FormatException("Missing binding: " + required);
            return result;
        }
    }
}
