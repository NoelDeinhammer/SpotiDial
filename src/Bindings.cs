using System;
using System.Collections.Generic;

namespace SpotifyVolumeKnob
{
    // What has to be held down while the trigger is pressed
    public enum HoldKind
    {
        Main,        // follows the "Hold hotkey" chosen on the General page
        None,
        Ctrl,
        Alt,
        Shift,
        Win,
        CtrlShift,
        CtrlAlt,
        MouseMiddle,
        MouseX1,
        MouseX2,
        MouseRight
    }

    // The input that triggers the action
    public enum InputKind
    {
        Key,
        MouseLeft,
        MouseRight,
        MouseMiddle,
        MouseX1,
        MouseX2,
        WheelUp,
        WheelDown
    }

    public enum ActionKind
    {
        VolumeUp,
        VolumeDown,
        PlayPause,
        NextTrack,
        PrevTrack,
        Mute,
        Preset25,
        Preset50,
        Preset75,
        Preset100
    }

    public sealed class KeyBinding
    {
        public ActionKind Action;
        public HoldKind Hold;
        public InputKind Input;
        public int Vk;

        public KeyBinding(ActionKind action, HoldKind hold, InputKind input, int vk)
        {
            Action = action;
            Hold = hold;
            Input = input;
            Vk = (input == InputKind.Key) ? vk : 0;
        }

        public KeyBinding Clone()
        {
            return new KeyBinding(Action, Hold, Input, Vk);
        }

        public string Serialize()
        {
            return Action.ToString() + "|" + Hold.ToString() + "|" + Input.ToString() + "|" + Vk.ToString();
        }

        public static KeyBinding TryParse(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string[] parts = s.Split('|');
            if (parts.Length != 4) return null;

            ActionKind a;
            HoldKind h;
            InputKind i;
            int vk;
            if (!Enum.TryParse<ActionKind>(parts[0], true, out a)) return null;
            if (!Enum.TryParse<HoldKind>(parts[1], true, out h)) return null;
            if (!Enum.TryParse<InputKind>(parts[2], true, out i)) return null;
            if (!int.TryParse(parts[3], out vk)) return null;
            if (i == InputKind.Key && (vk <= 0 || vk > 255)) return null;
            return new KeyBinding(a, h, i, vk);
        }
    }

    public static class Bindings
    {
        public const int VK_LEFT = 0x25;
        public const int VK_RIGHT = 0x27;
        public const int VK_VOLUME_MUTE = 0xAD;
        public const int VK_VOLUME_DOWN = 0xAE;
        public const int VK_VOLUME_UP = 0xAF;
        public const int MaxPerAction = 3;

        public static readonly ActionKind[] AllActions = new ActionKind[]
        {
            ActionKind.VolumeUp,
            ActionKind.VolumeDown,
            ActionKind.PlayPause,
            ActionKind.NextTrack,
            ActionKind.PrevTrack,
            ActionKind.Mute,
            ActionKind.Preset25,
            ActionKind.Preset50,
            ActionKind.Preset75,
            ActionKind.Preset100
        };

        public static readonly HoldKind[] MainHoldChoices = new HoldKind[]
        {
            HoldKind.Ctrl, HoldKind.Alt, HoldKind.Shift, HoldKind.Win, HoldKind.CtrlShift, HoldKind.CtrlAlt
        };

        public static List<KeyBinding> CreateDefaults()
        {
            List<KeyBinding> list = new List<KeyBinding>();
            list.Add(new KeyBinding(ActionKind.VolumeUp, HoldKind.Main, InputKind.Key, VK_VOLUME_UP));
            list.Add(new KeyBinding(ActionKind.VolumeDown, HoldKind.Main, InputKind.Key, VK_VOLUME_DOWN));

            list.Add(new KeyBinding(ActionKind.PlayPause, HoldKind.Main, InputKind.Key, VK_VOLUME_MUTE));
            list.Add(new KeyBinding(ActionKind.PlayPause, HoldKind.MouseMiddle, InputKind.MouseX1, 0));
            list.Add(new KeyBinding(ActionKind.PlayPause, HoldKind.MouseMiddle, InputKind.MouseX2, 0));

            list.Add(new KeyBinding(ActionKind.NextTrack, HoldKind.Main, InputKind.Key, VK_RIGHT));
            list.Add(new KeyBinding(ActionKind.NextTrack, HoldKind.MouseMiddle, InputKind.MouseRight, 0));

            list.Add(new KeyBinding(ActionKind.PrevTrack, HoldKind.Main, InputKind.Key, VK_LEFT));
            list.Add(new KeyBinding(ActionKind.PrevTrack, HoldKind.MouseMiddle, InputKind.MouseLeft, 0));

            list.Add(new KeyBinding(ActionKind.Preset25, HoldKind.Main, InputKind.Key, 0x31));
            list.Add(new KeyBinding(ActionKind.Preset50, HoldKind.Main, InputKind.Key, 0x32));
            list.Add(new KeyBinding(ActionKind.Preset75, HoldKind.Main, InputKind.Key, 0x33));
            list.Add(new KeyBinding(ActionKind.Preset100, HoldKind.Main, InputKind.Key, 0x34));
            return list;
        }

        public static HoldKind Resolve(HoldKind hold, HoldKind main)
        {
            return hold == HoldKind.Main ? main : hold;
        }

        public static bool IsMouseHold(HoldKind h)
        {
            return h == HoldKind.MouseMiddle || h == HoldKind.MouseX1 || h == HoldKind.MouseX2 || h == HoldKind.MouseRight;
        }

        public static bool SameTrigger(KeyBinding a, KeyBinding b, HoldKind main)
        {
            if (a.Input != b.Input) return false;
            if (a.Input == InputKind.Key && a.Vk != b.Vk) return false;
            return Resolve(a.Hold, main) == Resolve(b.Hold, main);
        }

        public static float PresetLevel(ActionKind a)
        {
            switch (a)
            {
                case ActionKind.Preset25: return 0.25f;
                case ActionKind.Preset50: return 0.50f;
                case ActionKind.Preset75: return 0.75f;
                case ActionKind.Preset100: return 1.00f;
                default: return -1f;
            }
        }
    }
}
