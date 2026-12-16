using System;
using System.Collections.Generic;
using System.Linq;
using VRage;
using VRage.Input;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>The keyboard and the mouse, as the game's own input code reads them.</summary>
    internal sealed class Hands : IVRageInput, IVRageInput2
    {
        internal static readonly Hands Both = new Hands();
        static readonly Dictionary<string, MyKeys[]> Names = new Dictionary<string, MyKeys[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "ctrl", new[] { MyKeys.LeftControl, MyKeys.Control } }, { "shift", new[] { MyKeys.LeftShift, MyKeys.Shift } },
            { "alt", new[] { MyKeys.LeftAlt, MyKeys.Alt } }, { "Return", new[] { MyKeys.Enter } }, { "BackSpace", new[] { MyKeys.Back } },
            { "esc", new[] { MyKeys.Escape } }, { "slash", new[] { MyKeys.OemQuestion } }, { "equal", new[] { MyKeys.OemPlus } },
            { "minus", new[] { MyKeys.OemMinus } }, { "period", new[] { MyKeys.OemPeriod } }, { "comma", new[] { MyKeys.OemComma } },
            { "prior", new[] { MyKeys.PageUp } }, { "page_up", new[] { MyKeys.PageUp } }, { "next", new[] { MyKeys.PageDown } }, { "page_down", new[] { MyKeys.PageDown } },
        };

        readonly HashSet<MyKeys> down = new HashSet<MyKeys>();
        readonly HashSet<MyKeys> held = new HashSet<MyKeys>();     // by setk do hold, until release
        readonly List<char> typed = new List<char>();
        MyMouseState mouse, heldMouse;

        /// <summary>chord: keys joined by +, named as setk live key names them. False when there is no such key.</summary>
        internal bool Press(string chord)
        {
            foreach (string name in chord.Split('+'))
            {
                MyKeys[] keys = Keys(name);
                if (keys == null)
                    return false;
                down.UnionWith(keys);
            }
            return true;
        }

        static MyKeys[] Keys(string name)
        {
            MyKeys key;
            MyKeys[] keys;
            if (Names.TryGetValue(name, out keys))
                return keys;
            if (Enum.TryParse(name.Length == 1 && char.IsDigit(name[0]) ? "D" + name : name, true, out key))
                return new[] { key };
            return null;
        }

        /// <summary>One key, or mouse1-3 (left, middle, right), down until it is let go. False when there is no such key.</summary>
        internal bool Hold(string name, bool press, int x, int y)
        {
            string lower = name.ToLowerInvariant();
            if (lower == "mouse1" || lower == "mouse2" || lower == "mouse3")
            {
                if (press)
                    MousePosition = new Vector2(x, y);
                if (lower == "mouse1") heldMouse.LeftButton = press;
                else if (lower == "mouse2") heldMouse.MiddleButton = press;
                else heldMouse.RightButton = press;
                return true;
            }
            MyKeys[] keys = Keys(name);
            if (keys == null)
                return false;
            if (press)
            {
                held.UnionWith(keys);
                down.UnionWith(keys);
            }
            else
            {
                held.ExceptWith(keys);
                down.ExceptWith(keys);
            }
            return true;
        }

        internal void Click(int x, int y, int button)
        {
            MousePosition = new Vector2(x, y);
            mouse.LeftButton = button == 1;
            mouse.MiddleButton = button == 2;
            mouse.RightButton = button == 3;
        }

        /// <summary>Lets go of what key and click pressed; what hold holds stays down.</summary>
        internal void Release()
        {
            down.Clear();
            down.UnionWith(held);
            mouse = default(MyMouseState);
        }

        /// <summary>Lets go of everything, held or not: a world that unloads leaves nothing down for the next.</summary>
        internal void Clear()
        {
            held.Clear();
            heldMouse = default(MyMouseState);
            typed.Clear();
            Release();
        }

        public void AddChar(char letter) { typed.Add(letter); }

        public void GetBufferedTextInput(ref List<char> text)
        {
            text.Clear();
            text.AddRange(typed);
            typed.Clear();
        }

        public Vector2 MousePosition { get; set; }
        public Vector2 MouseAreaSize { get { return new Vector2(Screens.Width, Screens.Height); } }
        public bool MouseCapture { get; set; }
        public bool ShowCursor { get; set; }
        public int KeyboardDelay { get { return 1; } }
        public int KeyboardSpeed { get { return 31; } }

        public unsafe void GetAsyncKeyStates(byte* bits)
        {
            foreach (MyKeys key in down)
                bits[(int)key / 8] |= (byte)(1 << (int)key % 8);
        }

        public void GetMouseState(out MyMouseState state)
        {
            state = mouse;
            state.LeftButton |= heldMouse.LeftButton;
            state.MiddleButton |= heldMouse.MiddleButton;
            state.RightButton |= heldMouse.RightButton;
        }

        public uint[] DeveloperKeys { get { return new uint[4]; } }
        public bool IsCorrectlyInitialized { get { return true; } }
        public List<string> EnumerateJoystickNames() { return new List<string>(); }
        public List<MyJoystickInfo> EnumerateJoystickDevices() { return new List<MyJoystickInfo>(); }
        public string InitializeJoystickIfPossible(int id, string name, string other) { return null; }
        public bool IsJoystickAxisSupported(int id, MyJoystickAxesEnum axis) { return false; }
        public bool IsJoystickConnected(int id) { return false; }
        public void GetJoystickState(int id, ref MyJoystickState state) { }
        public void ShowVirtualKeyboardIfNeeded(Action<string> done, Action cancelled, string text, string title, int length) { }
        public void Dispose() { }
    }
}
