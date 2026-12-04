using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VNHook
{
    /// <summary>
    /// Holds the Left Ctrl key down (the usual "skip" key in visual novels) for automation, the way a held key does:
    /// a key-down now and then. Keys always go to the window in front, so it only holds while the game is in front
    /// and lets go the moment another window is (so typing elsewhere never turns into Ctrl shortcuts).
    /// </summary>
    sealed class CtrlHold
    {
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint Type; public InputUnion U; }
        [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Key; }
        [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int Dx, Dy; public uint Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }

        const uint INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_SCANCODE = 0x8;
        const ushort VK_LCONTROL = 0xA2, SCAN_LCONTROL = 0x1D;

        readonly object sync = new object();
        IntPtr game;
        volatile bool want, down;
        Thread worker;

        public bool Holding => want;

        /// <summary>True while the game is the window in front (so the key reaches it).</summary>
        public bool GameInFront => game != IntPtr.Zero && GetForegroundWindow() == game;

        public void Hold(IntPtr gameWindow)
        {
            lock (sync)
            {
                game = gameWindow;
                want = true;
                if (worker != null) return;
                worker = new Thread(Loop) { IsBackground = true, Name = "Ctrl skip" };
                worker.Start();
            }
        }

        public void Release()
        {
            want = false;
            lock (sync) if (down) { Send(true); down = false; }
        }

        void Loop()
        {
            while (true)
            {
                bool hold = want && GameInFront;
                lock (sync)
                {
                    if (hold) { Send(false); down = true; }            // repeated key-downs, like a held key
                    else if (down) { Send(true); down = false; }
                    if (!want && !down) { worker = null; return; }
                }
                Thread.Sleep(40);
            }
        }

        static void Send(bool up)
        {
            var input = new INPUT { Type = INPUT_KEYBOARD };
            input.U.Key = new KEYBDINPUT { Vk = VK_LCONTROL, Scan = SCAN_LCONTROL, Flags = KEYEVENTF_SCANCODE | (up ? KEYEVENTF_KEYUP : 0) };
            SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
        }
    }
}
