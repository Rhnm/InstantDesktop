using System;
using System.Collections.Generic;

namespace InstantDesktop
{
    /// <summary>
    /// Snapshot of which modifier keys Windows considers "held down" at one instant.
    /// </summary>
    internal struct ModifierState
    {
        public bool LeftWin;
        public bool RightWin;
        public bool Ctrl;
        public bool LeftAlt;
        public bool RightAlt;
        public bool LeftShift;
        public bool RightShift;

        public bool Win { get { return LeftWin || RightWin; } }
        public bool Alt { get { return LeftAlt || RightAlt; } }
        public bool Shift { get { return LeftShift || RightShift; } }
    }

    /// <summary>
    /// What the keyboard engine should do with one key event.
    /// Every value except PassThrough also hides the key from the rest of Windows.
    /// </summary>
    internal enum ShortcutAction
    {
        PassThrough,    // Not ours: let Windows and other apps see the key
        Swallow,        // Ours, but there is nothing more to do (e.g. the matching key release)
        SwitchLeft,     // Go to the previous virtual desktop
        SwitchRight,    // Go to the next virtual desktop
        JumpToDesktop,  // Win+Alt+number: go straight to that desktop
        JumpToLast,     // Win+Alt+`: go back to the desktop used before this one
        OpenSwitcher,   // Win+Tab pressed: open the Alt+Tab overlay
        StepSwitcher,   // Tab pressed again while the overlay is open
        CommitSwitcher  // Win released: pick the highlighted window
    }

    /// <summary>
    /// One synthetic key press or release that the engine will send with SendInput.
    /// </summary>
    internal struct KeyStep
    {
        public int Vk;
        public bool IsUp;

        public static KeyStep Down(int vk) { return new KeyStep { Vk = vk, IsUp = false }; }
        public static KeyStep Up(int vk) { return new KeyStep { Vk = vk, IsUp = true }; }
    }

    /// <summary>
    /// The "brain" of the app: decides what each key event means.
    ///
    /// This class never calls Windows. It only looks at the values passed in, so every
    /// shortcut rule can be checked by the automated tests in tests/ShortcutLogicTests.cs
    /// without touching a real keyboard.
    /// </summary>
    internal sealed class ShortcutLogic
    {
        private readonly AppConfig _config;

        // True from Win+Tab until Win is released (the Alt+Tab overlay is being held open).
        private bool _switcherOpen;

        // Which Win keys the user is still physically holding while the overlay is open.
        // Windows itself thinks Win is up during that time, because we released it.
        private bool _leftWinHeld;
        private bool _rightWinHeld;

        // Remembers which key presses we hid, so we also hide the matching releases.
        private readonly bool[] _pressWasHidden = new bool[256];

        public ShortcutLogic(AppConfig config)
        {
            _config = config;
        }

        /// <summary>
        /// False on Windows versions where the order of the desktops cannot be read.
        /// Win+Alt+number then keeps its normal Windows meaning.
        /// </summary>
        public bool CanJump { get; set; }

        public bool SwitcherOpen
        {
            get { return _switcherOpen; }
        }

        /// <summary>
        /// Forgets everything about the current chord.
        /// </summary>
        public void Reset()
        {
            _switcherOpen = false;
            _leftWinHeld = false;
            _rightWinHeld = false;
            Array.Clear(_pressWasHidden, 0, _pressWasHidden.Length);
        }

        /// <summary>
        /// Decides what to do with one key press or release.
        /// "held" describes the modifier keys just before this event, and "alreadyDown" says
        /// whether Windows already believed this key was down (true for keyboard auto-repeat).
        /// </summary>
        public ShortcutAction Decide(int vk, bool isDown, bool alreadyDown, ModifierState held)
        {
            if (vk < 0 || vk >= _pressWasHidden.Length) return ShortcutAction.PassThrough;

            if (vk == NativeMethods.VK_LWIN || vk == NativeMethods.VK_RWIN)
            {
                return DecideWinKey(vk, isDown);
            }

            if (!isDown)
            {
                bool wasHidden = _pressWasHidden[vk];
                _pressWasHidden[vk] = false;
                return wasHidden ? ShortcutAction.Swallow : ShortcutAction.PassThrough;
            }

            ShortcutAction action = _config.Enabled ? DecideKeyPress(vk, held) : ShortcutAction.PassThrough;

            // Holding the key down must not keep bouncing between two desktops.
            bool isRepeat = _pressWasHidden[vk];
            if (isRepeat && (action == ShortcutAction.JumpToDesktop || action == ShortcutAction.JumpToLast))
            {
                action = ShortcutAction.Swallow;
            }

            // If Windows already saw this key go down (say comma was held before Win), it must
            // also see the release, or it would believe the key is stuck.
            _pressWasHidden[vk] = (action != ShortcutAction.PassThrough) && !alreadyDown;
            return action;
        }

        // While the overlay is open, Windows must not see Win at all: a Win press would close
        // the overlay, and a lone Win release would pop up the Start menu.
        private ShortcutAction DecideWinKey(int vk, bool isDown)
        {
            if (!_switcherOpen) return ShortcutAction.PassThrough;

            if (vk == NativeMethods.VK_LWIN) _leftWinHeld = isDown;
            else _rightWinHeld = isDown;

            if (_leftWinHeld || _rightWinHeld) return ShortcutAction.Swallow;

            _switcherOpen = false;
            return ShortcutAction.CommitSwitcher;
        }

        private ShortcutAction DecideKeyPress(int vk, ModifierState held)
        {
            if (_switcherOpen)
            {
                // Arrows, Esc, Shift and so on go straight to the Alt+Tab overlay.
                return (vk == NativeMethods.VK_TAB) ? ShortcutAction.StepSwitcher : ShortcutAction.PassThrough;
            }

            if (!held.Win) return ShortcutAction.PassThrough;
            if (held.Alt) return DecideWinAltKey(vk, held);

            switch (vk)
            {
                case NativeMethods.VK_TAB:
                    if (!_config.EnableWinTabAsAltTab || held.Ctrl) return ShortcutAction.PassThrough;
                    _switcherOpen = true;
                    _leftWinHeld = held.LeftWin;
                    _rightWinHeld = held.RightWin;
                    return ShortcutAction.OpenSwitcher;

                case NativeMethods.VK_LEFT:
                case NativeMethods.VK_RIGHT:
                    if (!_config.EnableCtrlWinArrows || !held.Ctrl) return ShortcutAction.PassThrough;
                    return (vk == NativeMethods.VK_LEFT) ? ShortcutAction.SwitchLeft : ShortcutAction.SwitchRight;

                case NativeMethods.VK_OEM_COMMA:
                case NativeMethods.VK_OEM_PERIOD:
                    if (!_config.EnableWinCommaPeriod || held.Ctrl) return ShortcutAction.PassThrough;
                    if (!held.Shift && !_config.AllowUnshiftedCommaPeriod) return ShortcutAction.PassThrough;
                    return (vk == NativeMethods.VK_OEM_COMMA) ? ShortcutAction.SwitchLeft : ShortcutAction.SwitchRight;

                default:
                    return ShortcutAction.PassThrough;
            }
        }

        private ShortcutAction DecideWinAltKey(int vk, ModifierState held)
        {
            if (!CanJump || !_config.EnableDesktopJump || held.Ctrl || held.Shift) return ShortcutAction.PassThrough;

            if (vk >= NativeMethods.VK_1 && vk <= NativeMethods.VK_9) return ShortcutAction.JumpToDesktop;
            if (vk == NativeMethods.VK_OEM_3) return ShortcutAction.JumpToLast;
            return ShortcutAction.PassThrough;
        }

        // ====================================================================
        // Synthetic key sequences
        // ====================================================================

        /// <summary>
        /// Builds Ctrl + Win + Left/Right, the shortcut Windows itself uses to switch desktops,
        /// with the arrow pressed "count" times. Modifiers the user already holds are reused.
        /// Shift and Alt are lifted for a moment so Windows sees exactly Ctrl + Win + Arrow.
        /// </summary>
        public static KeyStep[] BuildSwitchSequence(int arrowVk, ModifierState held, int count)
        {
            List<KeyStep> steps = new List<KeyStep>(16);

            if (held.Alt) AddUnusedKeyTap(steps);
            if (held.LeftAlt) steps.Add(KeyStep.Up(NativeMethods.VK_LMENU));
            if (held.RightAlt) steps.Add(KeyStep.Up(NativeMethods.VK_RMENU));
            if (held.LeftShift) steps.Add(KeyStep.Up(NativeMethods.VK_LSHIFT));
            if (held.RightShift) steps.Add(KeyStep.Up(NativeMethods.VK_RSHIFT));
            if (!held.Ctrl) steps.Add(KeyStep.Down(NativeMethods.VK_LCONTROL));
            if (!held.Win) steps.Add(KeyStep.Down(NativeMethods.VK_LWIN));

            for (int i = 0; i < count; i++)
            {
                steps.Add(KeyStep.Down(arrowVk));
                steps.Add(KeyStep.Up(arrowVk));
            }

            if (!held.Win) steps.Add(KeyStep.Up(NativeMethods.VK_LWIN));
            if (!held.Ctrl) steps.Add(KeyStep.Up(NativeMethods.VK_LCONTROL));
            if (held.RightShift) steps.Add(KeyStep.Down(NativeMethods.VK_RSHIFT));
            if (held.LeftShift) steps.Add(KeyStep.Down(NativeMethods.VK_LSHIFT));
            if (held.RightAlt) steps.Add(KeyStep.Down(NativeMethods.VK_RMENU));
            if (held.LeftAlt) steps.Add(KeyStep.Down(NativeMethods.VK_LMENU));
            if (held.Alt) AddUnusedKeyTap(steps);

            return steps.ToArray();
        }

        /// <summary>
        /// Sent when a Win+Alt shortcut was hidden from Windows. Without another key in between,
        /// letting go of Win and Alt would open the Start menu and the app's menu bar.
        /// It also makes us the app that sent the latest input, which Windows requires before
        /// it lets us bring another window to the front.
        /// </summary>
        public static KeyStep[] BuildUnusedKeyTap()
        {
            List<KeyStep> steps = new List<KeyStep>(2);
            AddUnusedKeyTap(steps);
            return steps.ToArray();
        }

        private static void AddUnusedKeyTap(List<KeyStep> steps)
        {
            steps.Add(KeyStep.Down(NativeMethods.VK_UNUSED));
            steps.Add(KeyStep.Up(NativeMethods.VK_UNUSED));
        }

        /// <summary>
        /// Opens the Alt+Tab overlay. Alt goes down BEFORE Win comes up, so Windows treats Win
        /// as part of a chord instead of opening the Start menu. Alt then stays down.
        /// </summary>
        public static KeyStep[] BuildOpenSwitcherSequence(ModifierState held)
        {
            List<KeyStep> steps = new List<KeyStep>(5);
            steps.Add(KeyStep.Down(NativeMethods.VK_LMENU));
            if (held.LeftWin) steps.Add(KeyStep.Up(NativeMethods.VK_LWIN));
            if (held.RightWin) steps.Add(KeyStep.Up(NativeMethods.VK_RWIN));
            steps.Add(KeyStep.Down(NativeMethods.VK_TAB));
            steps.Add(KeyStep.Up(NativeMethods.VK_TAB));
            return steps.ToArray();
        }

        /// <summary>
        /// Moves the overlay on by one window. Presses Alt again if something released it.
        /// </summary>
        public static KeyStep[] BuildStepSwitcherSequence(ModifierState held)
        {
            List<KeyStep> steps = new List<KeyStep>(3);
            if (!held.Alt) steps.Add(KeyStep.Down(NativeMethods.VK_LMENU));
            steps.Add(KeyStep.Down(NativeMethods.VK_TAB));
            steps.Add(KeyStep.Up(NativeMethods.VK_TAB));
            return steps.ToArray();
        }

        /// <summary>
        /// Closes the overlay and switches to the highlighted window by letting go of Alt.
        /// </summary>
        public static KeyStep[] BuildCommitSwitcherSequence()
        {
            return new[] { KeyStep.Up(NativeMethods.VK_LMENU) };
        }
    }
}
