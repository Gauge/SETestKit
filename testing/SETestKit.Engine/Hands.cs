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
        readonly List<char> typed = new List<char>();
        MyMouseState mouse;

        /// <summary>chord: keys joined by +, named as setk live key names them. False when there is no such key.</summary>
        internal bool Press(string chord)
        {
            foreach (string name in chord.Split('+'))
            {
                MyKeys key;
                MyKeys[] keys;
                if (Names.TryGetValue(name, out keys))
                    down.UnionWith(keys);
                else if (Enum.TryParse(name.Length == 1 && char.IsDigit(name[0]) ? "D" + name : name, true, out key))
                    down.Add(key);
                else
                    return false;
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

        internal void Release()
        {
            down.Clear();
            mouse = default(MyMouseState);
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

        public void GetMouseState(out MyMouseState state) { state = mouse; }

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
