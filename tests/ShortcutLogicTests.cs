using System;
using System.Collections.Generic;

namespace InstantDesktop
{
    /// <summary>
    /// Automated tests for the shortcut rules in src/ShortcutLogic.cs.
    /// They use a pretend keyboard, so nothing is typed on the real PC. Run with: .\test.ps1
    /// </summary>
    internal static class ShortcutLogicTests
    {
        private const int VK_C = 0x43;
        private const int VK_ESCAPE = 0x1B;

        private const int LWin = NativeMethods.VK_LWIN;
        private const int RWin = NativeMethods.VK_RWIN;
        private const int LCtrl = NativeMethods.VK_LCONTROL;
        private const int LAlt = NativeMethods.VK_LMENU;
        private const int RAlt = NativeMethods.VK_RMENU;
        private const int Four = NativeMethods.VK_1 + 3;
        private const int Backtick = NativeMethods.VK_OEM_3;
        private const int LShift = NativeMethods.VK_LSHIFT;
        private const int RShift = NativeMethods.VK_RSHIFT;
        private const int Tab = NativeMethods.VK_TAB;
        private const int Left = NativeMethods.VK_LEFT;
        private const int Right = NativeMethods.VK_RIGHT;
        private const int Comma = NativeMethods.VK_OEM_COMMA;
        private const int Period = NativeMethods.VK_OEM_PERIOD;

        private static int _failures = 0;
        private static int _checks = 0;

        /// <summary>
        /// Behaves like Windows does for us: tracks which keys are down, asks ShortcutLogic about
        /// every event, and applies the synthetic keys the real engine would send.
        /// </summary>
        private sealed class FakeKeyboard
        {
            public readonly AppConfig Config = new AppConfig();
            public readonly ShortcutLogic Logic;
            public readonly HashSet<int> KeysDown = new HashSet<int>(); // What Windows thinks is down
            public readonly List<string> Chords = new List<string>();   // Arrow/Tab presses Windows received

            public FakeKeyboard()
            {
                Logic = new ShortcutLogic(Config);
                Logic.CanJump = true;
            }

            public ShortcutAction Down(int vk) { return Event(vk, true); }
            public ShortcutAction Up(int vk) { return Event(vk, false); }

            public ShortcutAction Tap(int vk)
            {
                ShortcutAction action = Down(vk);
                Up(vk);
                return action;
            }

            // Tools such as PowerToys change Windows' view of the keys without telling our logic.
            public void OtherToolSets(int vk, bool down)
            {
                Apply(vk, down);
            }

            private ModifierState Held()
            {
                ModifierState held;
                held.LeftWin = KeysDown.Contains(LWin);
                held.RightWin = KeysDown.Contains(RWin);
                held.Ctrl = KeysDown.Contains(LCtrl);
                held.LeftAlt = KeysDown.Contains(LAlt);
                held.RightAlt = KeysDown.Contains(RAlt);
                held.LeftShift = KeysDown.Contains(LShift);
                held.RightShift = KeysDown.Contains(RShift);
                return held;
            }

            private ShortcutAction Event(int vk, bool isDown)
            {
                ModifierState held = Held();
                ShortcutAction action = Logic.Decide(vk, isDown, KeysDown.Contains(vk), held);
                switch (action)
                {
                    case ShortcutAction.PassThrough: Apply(vk, isDown); break;
                    case ShortcutAction.SwitchLeft: Send(ShortcutLogic.BuildSwitchSequence(Left, held, 1)); break;
                    case ShortcutAction.SwitchRight: Send(ShortcutLogic.BuildSwitchSequence(Right, held, 1)); break;
                    case ShortcutAction.JumpToDesktop:
                    case ShortcutAction.JumpToLast:
                        // Pretend the target desktop is empty: the arrow-key fallback is the harder case.
                        Send(ShortcutLogic.BuildUnusedKeyTap());
                        Send(ShortcutLogic.BuildSwitchSequence(Right, Held(), 2));
                        break;
                    case ShortcutAction.OpenSwitcher: Send(ShortcutLogic.BuildOpenSwitcherSequence(held)); break;
                    case ShortcutAction.StepSwitcher: Send(ShortcutLogic.BuildStepSwitcherSequence(held)); break;
                    case ShortcutAction.CommitSwitcher: Send(ShortcutLogic.BuildCommitSwitcherSequence()); break;
                }
                return action;
            }

            private void Send(KeyStep[] steps)
            {
                foreach (KeyStep step in steps) Apply(step.Vk, !step.IsUp);
            }

            private void Apply(int vk, bool down)
            {
                if (down && (vk == Left || vk == Right || vk == Tab || vk == Comma || vk == Period))
                {
                    ModifierState held = Held();
                    Chords.Add((held.Ctrl ? "Ctrl+" : "") + (held.Win ? "Win+" : "") + (held.Alt ? "Alt+" : "")
                        + ((held.LeftShift || held.RightShift) ? "Shift+" : "") + NameOf(vk));
                }
                if (down) KeysDown.Add(vk);
                else KeysDown.Remove(vk);
            }

            private static string NameOf(int vk)
            {
                switch (vk)
                {
                    case Left: return "Left";
                    case Right: return "Right";
                    case Tab: return "Tab";
                    case Comma: return "Comma";
                    default: return "Period";
                }
            }
        }

        private static int Main()
        {
            WinCommaAndPeriodSwitchDesktops();
            CtrlWinArrowsSwitchDesktops();
            ShiftIsLiftedDuringSwitchAndRestored();
            RapidTapsEachSwitchOnce();
            WinTabHoldsAltUntilWinIsReleased();
            WinTabWithBothWinKeys();
            OverlayLetsOtherKeysThrough();
            StepPressesAltAgainIfItWasReleased();
            KeysHandedBackByPowerToysStillWork();
            PowerToysOutputIsNotMistakenForOurShortcuts();
            OrdinaryTypingIsNeverTouched();
            SettingsAreRespected();
            LostReleaseDoesNotEatALaterKey();
            KeyHeldBeforeWinIsStillReleased();
            HotkeyFallbackAddsMissingModifiers();
            WinAltNumberJumps();
            WinAltNumberCanBeLeftToWindows();
            LastDesktopIgnoresDesktopsPassedThrough();
            RandomKeyMashingNeverLeavesAKeyStuck();

            Console.WriteLine("{0} checks, {1} failed", _checks, _failures);
            return _failures == 0 ? 0 : 1;
        }

        private static void WinCommaAndPeriodSwitchDesktops()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            Check("Win+, goes left", kb.Tap(Comma) == ShortcutAction.SwitchLeft);
            Check("Win+. goes right", kb.Tap(Period) == ShortcutAction.SwitchRight);
            kb.Up(LWin);
            CheckChords("Windows only sees its own switch shortcut", kb, "Ctrl+Win+Left", "Ctrl+Win+Right");
            CheckNothingStuck("Win+, / Win+.", kb);
        }

        private static void CtrlWinArrowsSwitchDesktops()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LCtrl);
            kb.Down(RWin);
            Check("Ctrl+Win+Left goes left", kb.Tap(Left) == ShortcutAction.SwitchLeft);
            Check("Ctrl+Win+Right goes right", kb.Tap(Right) == ShortcutAction.SwitchRight);
            Check("Ctrl and Win stay held for the next tap", kb.KeysDown.Contains(LCtrl) && kb.KeysDown.Contains(RWin));
            kb.Up(RWin);
            kb.Up(LCtrl);
            CheckChords("arrows are forwarded once each", kb, "Ctrl+Win+Left", "Ctrl+Win+Right");
            CheckNothingStuck("Ctrl+Win+arrows", kb);
        }

        private static void ShiftIsLiftedDuringSwitchAndRestored()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Down(RShift);
            Check("Win+Shift+. goes right", kb.Tap(Period) == ShortcutAction.SwitchRight);
            Check("Shift is held again afterwards", kb.KeysDown.Contains(RShift));
            kb.Up(RShift);
            kb.Up(LWin);
            CheckChords("Shift does not leak into the switch", kb, "Ctrl+Win+Right");
            CheckNothingStuck("Win+Shift+.", kb);
        }

        private static void RapidTapsEachSwitchOnce()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            for (int i = 0; i < 5; i++) kb.Tap(Period);
            kb.Up(LWin);
            Check("five taps make five switches", kb.Chords.Count == 5);
            CheckNothingStuck("rapid taps", kb);
        }

        private static void WinTabHoldsAltUntilWinIsReleased()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            Check("Win+Tab opens the switcher", kb.Tap(Tab) == ShortcutAction.OpenSwitcher);
            Check("Alt is held open", kb.KeysDown.Contains(LAlt) && !kb.KeysDown.Contains(LWin));
            Check("Tab again moves on", kb.Tap(Tab) == ShortcutAction.StepSwitcher);
            kb.Down(LShift);
            Check("Shift+Tab moves back", kb.Tap(Tab) == ShortcutAction.StepSwitcher);
            kb.Up(LShift);
            Check("held-down Win key repeats are hidden", kb.Down(LWin) == ShortcutAction.Swallow);
            Check("releasing Win commits", kb.Up(LWin) == ShortcutAction.CommitSwitcher);
            CheckChords("Windows sees plain Alt+Tab", kb, "Alt+Tab", "Alt+Tab", "Alt+Shift+Tab");
            Check("switcher closed", !kb.Logic.SwitcherOpen);
            CheckNothingStuck("Win+Tab", kb);
        }

        private static void WinTabWithBothWinKeys()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Down(RWin);
            kb.Tap(Tab);
            Check("releasing one Win key keeps the switcher open", kb.Up(LWin) == ShortcutAction.Swallow && kb.Logic.SwitcherOpen);
            Check("releasing the other commits", kb.Up(RWin) == ShortcutAction.CommitSwitcher);
            CheckNothingStuck("both Win keys", kb);
        }

        private static void OverlayLetsOtherKeysThrough()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Tap(Tab);
            Check("arrow keys reach the overlay", kb.Tap(Right) == ShortcutAction.PassThrough);
            Check("Esc reaches the overlay", kb.Tap(VK_ESCAPE) == ShortcutAction.PassThrough);
            kb.Up(LWin);
            CheckNothingStuck("overlay keys", kb);
        }

        private static void StepPressesAltAgainIfItWasReleased()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Tap(Tab);
            kb.Tap(LAlt); // The user's own Alt tap also releases the Alt we were holding.
            kb.Tap(Tab);
            CheckChords("Tab never reaches an app without Alt", kb, "Alt+Tab", "Alt+Tab");
            kb.Up(LWin);
            CheckNothingStuck("Alt tapped during Win+Tab", kb);
        }

        // The "copy, then switch desktop" case. For Win+C -> Ctrl+C, PowerToys releases Win and
        // holds Ctrl. When the next key arrives it hides that key, puts Win back, and re-sends it.
        private static void KeysHandedBackByPowerToysStillWork()
        {
            foreach (int next in new[] { Comma, Period, Tab })
            {
                FakeKeyboard kb = new FakeKeyboard();
                kb.Down(LWin);
                kb.OtherToolSets(LWin, false);
                kb.OtherToolSets(LCtrl, true);
                kb.OtherToolSets(VK_C, true);
                kb.OtherToolSets(VK_C, false);

                ModifierState duringRemap = new ModifierState { Ctrl = true };
                Check("the original key press is left to PowerToys",
                    kb.Logic.Decide(next, true, false, duringRemap) == ShortcutAction.PassThrough);

                kb.OtherToolSets(LCtrl, false);
                kb.OtherToolSets(LWin, true);
                ShortcutAction expected = next == Comma ? ShortcutAction.SwitchLeft
                    : next == Period ? ShortcutAction.SwitchRight : ShortcutAction.OpenSwitcher;
                Check("the re-sent key triggers the shortcut", kb.Down(next) == expected);
                Check("its physical release is hidden", kb.Up(next) == ShortcutAction.Swallow);
                kb.Up(LWin);
                CheckNothingStuck("after a PowerToys remap", kb);
            }
        }

        // Win+] -> Ctrl+Tab and Win+[ -> Alt+Left: PowerToys has released Win by then.
        private static void PowerToysOutputIsNotMistakenForOurShortcuts()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.OtherToolSets(LCtrl, true);
            Check("Ctrl+Tab passes", kb.Tap(Tab) == ShortcutAction.PassThrough);
            kb.OtherToolSets(LCtrl, false);
            kb.OtherToolSets(LAlt, true);
            Check("Alt+Left passes", kb.Tap(Left) == ShortcutAction.PassThrough);
            Check("Alt+Tab passes", kb.Tap(Tab) == ShortcutAction.PassThrough);
        }

        private static void OrdinaryTypingIsNeverTouched()
        {
            FakeKeyboard kb = new FakeKeyboard();
            foreach (int vk in new[] { Comma, Period, Tab, Left, Right, VK_C })
            {
                Check("plain key passes: " + vk, kb.Down(vk) == ShortcutAction.PassThrough && kb.Up(vk) == ShortcutAction.PassThrough);
            }
            kb.Down(LCtrl);
            Check("Ctrl+Left passes", kb.Tap(Left) == ShortcutAction.PassThrough);
            kb.Up(LCtrl);
            kb.Down(LWin);
            Check("Win+Left (snap) passes", kb.Tap(Left) == ShortcutAction.PassThrough);
            Check("Win+C passes", kb.Tap(VK_C) == ShortcutAction.PassThrough);
            kb.Up(LWin);
            CheckNothingStuck("ordinary typing", kb);
        }

        private static void SettingsAreRespected()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Config.AllowUnshiftedCommaPeriod = false;
            kb.Down(LWin);
            Check("unshifted Win+. is left for the Emoji Picker", kb.Tap(Period) == ShortcutAction.PassThrough);
            kb.Down(LShift);
            Check("Win+Shift+. still switches", kb.Tap(Period) == ShortcutAction.SwitchRight);
            kb.Config.EnableWinCommaPeriod = false;
            Check("Win+Shift+. can be turned off", kb.Tap(Period) == ShortcutAction.PassThrough);
            kb.Up(LShift);
            kb.Config.EnableWinTabAsAltTab = false;
            Check("Win+Tab can be turned off", kb.Tap(Tab) == ShortcutAction.PassThrough);
            kb.Down(LCtrl);
            kb.Config.EnableCtrlWinArrows = false;
            Check("Ctrl+Win+Left can be turned off", kb.Tap(Left) == ShortcutAction.PassThrough);
            kb.Config.EnableCtrlWinArrows = true;
            kb.Config.Enabled = false;
            Check("the master switch turns everything off", kb.Tap(Left) == ShortcutAction.PassThrough);
        }

        private static void LostReleaseDoesNotEatALaterKey()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Down(Comma); // Its release never arrives (for example, a UAC prompt took over).
            kb.Up(LWin);
            Check("a later comma press passes", kb.Down(Comma) == ShortcutAction.PassThrough);
            Check("and so does its release", kb.Up(Comma) == ShortcutAction.PassThrough);
            CheckNothingStuck("lost release", kb);
        }

        // Found by the random test below: hold comma first, then press Win while it repeats.
        private static void KeyHeldBeforeWinIsStillReleased()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(Comma);
            kb.Down(LWin);
            Check("the repeat counts as Win+,", kb.Down(Comma) == ShortcutAction.SwitchLeft);
            Check("Windows sees the release", kb.Up(Comma) == ShortcutAction.PassThrough);
            kb.Up(LWin);
            CheckNothingStuck("comma held before Win", kb);
        }

        private static void HotkeyFallbackAddsMissingModifiers()
        {
            // The fallback hotkey can arrive after the user has already let go of everything.
            KeyStep[] steps = ShortcutLogic.BuildSwitchSequence(Right, new ModifierState(), 1);
            Check("full Ctrl+Win+Right is sent", steps.Length == 6
                && steps[0].Vk == LCtrl && !steps[0].IsUp && steps[1].Vk == LWin && !steps[1].IsUp
                && steps[2].Vk == Right && !steps[2].IsUp && steps[3].Vk == Right && steps[3].IsUp
                && steps[4].Vk == LWin && steps[4].IsUp && steps[5].Vk == LCtrl && steps[5].IsUp);
        }

        private static void WinAltNumberJumps()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            kb.Down(LAlt);
            Check("Win+Alt+4 jumps", kb.Down(Four) == ShortcutAction.JumpToDesktop);
            Check("holding 4 does not jump again", kb.Down(Four) == ShortcutAction.Swallow);
            Check("the release of 4 is hidden", kb.Up(Four) == ShortcutAction.Swallow);
            Check("Alt is held again after the arrow-key fallback", kb.KeysDown.Contains(LAlt));
            Check("Win+Alt+` goes back", kb.Tap(Backtick) == ShortcutAction.JumpToLast);
            Check("and works again on the next press", kb.Tap(Backtick) == ShortcutAction.JumpToLast);
            kb.Up(LAlt);
            kb.Up(LWin);
            Check("Alt does not leak into the switch", kb.Chords.Count == 6 && kb.Chords.TrueForAll(delegate(string c) { return c == "Ctrl+Win+Right"; }));
            CheckNothingStuck("Win+Alt+number", kb);
        }

        private static void WinAltNumberCanBeLeftToWindows()
        {
            FakeKeyboard kb = new FakeKeyboard();
            kb.Down(LWin);
            Check("Win+4 is not ours", kb.Tap(Four) == ShortcutAction.PassThrough);
            kb.Down(LAlt);
            kb.Down(LShift);
            Check("Win+Alt+Shift+4 is not ours", kb.Tap(Four) == ShortcutAction.PassThrough);
            kb.Up(LShift);
            kb.Config.EnableDesktopJump = false;
            Check("jumping can be turned off", kb.Tap(Four) == ShortcutAction.PassThrough);
            kb.Config.EnableDesktopJump = true;
            kb.Logic.CanJump = false;
            Check("unsupported Windows versions keep Win+Alt+4", kb.Tap(Four) == ShortcutAction.PassThrough);
            kb.Up(LWin);
            Check("Alt+4 is not ours", kb.Tap(Four) == ShortcutAction.PassThrough);
        }

        private static void LastDesktopIgnoresDesktopsPassedThrough()
        {
            Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
            int now = int.MaxValue - 1000; // Also proves that the tick counter may wrap around.
            DesktopHistory history = new DesktopHistory(a, now);

            history.Arrived(b, unchecked(now += 5000));
            history.Arrived(c, unchecked(now += 50));
            Check("b was only passed through", history.Previous == a && history.Current == c);

            history.Arrived(a, unchecked(now += 5000));
            Check("going back remembers c", history.Previous == c);
            history.Arrived(c, unchecked(now += 50));
            Check("flipping back and forth quickly still works", history.Previous == a && history.Current == c);
            history.Arrived(c, unchecked(now += 5000));
            Check("other registry changes are ignored", history.Previous == a);
        }

        // Presses and releases random keys, then lets go of everything. Whatever the order was,
        // no key may be left down and the switcher may not be left open.
        private static void RandomKeyMashingNeverLeavesAKeyStuck()
        {
            int[] keys = { LWin, RWin, LCtrl, LAlt, RAlt, LShift, RShift, Tab, Left, Right, Comma, Period, VK_C, Four, Backtick };
            for (int seed = 0; seed < 20000; seed++)
            {
                Random random = new Random(seed);
                FakeKeyboard kb = new FakeKeyboard();
                HashSet<int> fingers = new HashSet<int>();
                for (int i = 0; i < 40; i++)
                {
                    int vk = keys[random.Next(keys.Length)];
                    bool wasHeld = fingers.Contains(vk);
                    if (wasHeld && random.Next(4) != 0)
                    {
                        fingers.Remove(vk);
                        kb.Up(vk);
                    }
                    else
                    {
                        fingers.Add(vk); // Pressing a held key again is keyboard auto-repeat.
                        kb.Down(vk);
                    }
                }
                foreach (int vk in keys)
                {
                    if (fingers.Contains(vk)) kb.Up(vk);
                }
                if (kb.KeysDown.Count > 0 || kb.Logic.SwitcherOpen)
                {
                    Check("random mashing, seed " + seed + ", stuck keys: " + string.Join(",", kb.KeysDown), false);
                    return;
                }
            }
            Check("20,000 random sequences leave nothing stuck", true);
        }

        private static void CheckChords(string name, FakeKeyboard kb, params string[] expected)
        {
            string actual = string.Join(" ", kb.Chords);
            Check(name + " (got: " + actual + ")", actual == string.Join(" ", expected));
        }

        private static void CheckNothingStuck(string name, FakeKeyboard kb)
        {
            Check(name + ": no key left down", kb.KeysDown.Count == 0);
        }

        private static void Check(string name, bool passed)
        {
            _checks++;
            if (passed) return;
            _failures++;
            Console.WriteLine("FAILED: " + name);
        }
    }
}
