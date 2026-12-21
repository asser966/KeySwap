using System.ComponentModel;
using System.Runtime.InteropServices;

namespace KeySwap.Desktop;

internal sealed class KeyboardRemapper : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x0010;
    private const uint LlkhfLowerIlInjected = 0x0002;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint KeyeventfUnicode = 0x0004;
    private const uint KeyeventfScancode = 0x0008;
    private const uint InputKeyboard = 1;
    private const uint VkControl = 0x11;
    private const uint VkShift = 0x10;
    private const uint VkAlt = 0x12;
    private const uint VkLeftControl = 0xA2;
    private const uint VkRightControl = 0xA3;
    private const uint VkLeftShift = 0xA0;
    private const uint VkRightShift = 0xA1;
    private const uint VkLeftAlt = 0xA4;
    private const uint VkRightAlt = 0xA5;
    private const uint VkLeftWindows = 0x5B;
    private const uint VkRightWindows = 0x5C;

    private static readonly IReadOnlyDictionary<string, uint> ScanCodes =
        new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            ["Backquote"] = 0x29,
            ["Digit1"] = 0x02, ["Digit2"] = 0x03, ["Digit3"] = 0x04, ["Digit4"] = 0x05,
            ["Digit5"] = 0x06, ["Digit6"] = 0x07, ["Digit7"] = 0x08, ["Digit8"] = 0x09,
            ["Digit9"] = 0x0A, ["Digit0"] = 0x0B, ["Minus"] = 0x0C, ["Equal"] = 0x0D,
            ["KeyQ"] = 0x10, ["KeyW"] = 0x11, ["KeyE"] = 0x12, ["KeyR"] = 0x13,
            ["KeyT"] = 0x14, ["KeyY"] = 0x15, ["KeyU"] = 0x16, ["KeyI"] = 0x17,
            ["KeyO"] = 0x18, ["KeyP"] = 0x19, ["BracketLeft"] = 0x1A, ["BracketRight"] = 0x1B,
            ["KeyA"] = 0x1E, ["KeyS"] = 0x1F, ["KeyD"] = 0x20, ["KeyF"] = 0x21,
            ["KeyG"] = 0x22, ["KeyH"] = 0x23, ["KeyJ"] = 0x24, ["KeyK"] = 0x25,
            ["KeyL"] = 0x26, ["Semicolon"] = 0x27, ["Quote"] = 0x28, ["Backslash"] = 0x2B,
            ["KeyZ"] = 0x2C, ["KeyX"] = 0x2D, ["KeyC"] = 0x2E, ["KeyV"] = 0x2F,
            ["KeyB"] = 0x30, ["KeyN"] = 0x31, ["KeyM"] = 0x32, ["Comma"] = 0x33,
            ["Period"] = 0x34, ["Slash"] = 0x35, ["Space"] = 0x39
        };
    private static readonly IReadOnlyDictionary<string, uint> ShortcutScanCodes = CreateShortcutScanCodes();
    private static readonly HashSet<string> AllowedIds = new(
        ScanCodes.Keys.Concat(new[]
        {
            "Esc", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
            "Print", "Scroll", "Pause", "Backspace", "Tab", "CapsLock", "Enter", "ShiftLeft",
            "ShiftRight", "ControlLeft", "ControlRight", "MetaLeft", "MetaRight", "AltLeft",
            "AltRight", "ContextMenu"
        }),
        StringComparer.Ordinal);

    private readonly LowLevelKeyboardProc _hookCallback;
    private readonly HashSet<uint> _suppressedKeys = [];
    private readonly HashSet<uint> _shortcutSuppressedKeys = [];
    private readonly HashSet<uint> _physicalModifierKeys = [];
    private readonly HashSet<uint> _bufferedModifierKeys = [];
    private readonly HashSet<uint> _forwardedModifierKeys = [];
    private readonly HashSet<uint> _suppressedModifierKeys = [];
    private Dictionary<uint, KeyOutput> _mapping = [];
    private Dictionary<uint, List<ShortcutAssignment>> _shortcuts = [];
    private IntPtr _hook;

    public KeyboardRemapper()
    {
        _hookCallback = HandleKeyboardEvent;
    }

    public bool IsActive => _hook != IntPtr.Zero;

    private static IReadOnlyDictionary<string, uint> CreateShortcutScanCodes()
    {
        var scanCodes = ScanCodes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        for (var index = 1; index <= 10; index++)
            scanCodes.Add($"F{index}", (uint)(0x3A + index));
        scanCodes.Add("F11", 0x57);
        scanCodes.Add("F12", 0x58);
        return scanCodes;
    }

    public void Apply(IReadOnlyCollection<KeyAssignment> keys)
    {
        if (keys.Count != 77)
            throw new InvalidDataException("The app did not provide a complete 77-key layout.");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var next = new Dictionary<uint, KeyOutput>();
        foreach (var key in keys)
        {
            if (!seenIds.Add(key.Id))
                throw new InvalidDataException("The keyboard layout contains duplicate key positions.");
            if (!AllowedIds.Contains(key.Id))
                throw new InvalidDataException("The keyboard layout contains an unknown key position.");
            if (key.Main.Length > 12 || key.Alt.Length > 12 ||
                key.Main.Any(char.IsControl) || key.Alt.Any(char.IsControl))
                throw new InvalidDataException("Key assignments must be printable text of at most 12 characters.");

            if (!ScanCodes.TryGetValue(key.Id, out var scanCode))
                continue;

            var legend = key.Id == "Space" && key.Main == "Space" ? " " : key.Main;
            var main = legend.ToLowerInvariant();
            var shifted = key.Alt.Length > 0 ? key.Alt : legend.ToUpperInvariant();
            next.Add(scanCode, new KeyOutput(
                main,
                main.ToUpperInvariant(),
                shifted,
                shifted.ToLowerInvariant()));
        }

        if (next.Count != ScanCodes.Count)
            throw new InvalidDataException("The keyboard layout is missing one or more typeable key positions.");

        var previous = _mapping;
        _mapping = next;
        try
        {
            UpdateHook();
        }
        catch
        {
            _mapping = previous;
            throw;
        }
    }

    public void ApplyShortcuts(IReadOnlyCollection<ShortcutAssignment> shortcuts)
    {
        if (shortcuts.Count > 32)
            throw new InvalidDataException("A maximum of 32 custom shortcuts is supported.");

        var sources = new HashSet<string>(StringComparer.Ordinal);
        var next = new Dictionary<uint, List<ShortcutAssignment>>();
        foreach (var shortcut in shortcuts)
        {
            var source = ValidateChord(shortcut.Source, requireModifier: true);
            var replacement = ValidateChord(shortcut.Replacement, requireModifier: false);
            if (source.Key == replacement.Key &&
                source.Modifiers.SequenceEqual(replacement.Modifiers, StringComparer.Ordinal))
                throw new InvalidDataException("A shortcut cannot replace itself.");

            var signature = $"{string.Join("+", source.Modifiers)}|{source.Key}";
            if (!sources.Add(signature))
                throw new InvalidDataException("Each source shortcut can only be used once.");

            var assignment = new ShortcutAssignment(source, replacement);
            if (!next.TryGetValue(ShortcutScanCodes[source.Key], out var assignments))
            {
                assignments = [];
                next.Add(ShortcutScanCodes[source.Key], assignments);
            }
            assignments.Add(assignment);
        }

        if (_shortcuts.Count > 0 && next.Count == 0)
            FlushBufferedModifiers();

        var previous = _shortcuts;
        _shortcuts = next;
        try
        {
            UpdateHook();
        }
        catch
        {
            _shortcuts = previous;
            throw;
        }
    }

    public void Pause()
    {
        if (_hook == IntPtr.Zero)
            return;

        RestoreSuppressedModifiers();
        if (!UnhookWindowsHookEx(_hook))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not pause keyboard remapping.");
        _hook = IntPtr.Zero;
        ClearHeldKeyState();
    }

    public void Resume()
    {
        UpdateHook();
    }

    private void UpdateHook()
    {
        if (_mapping.Count > 0 || _shortcuts.Count > 0)
        {
            EnableHook();
            return;
        }

        if (_hook != IntPtr.Zero && !UnhookWindowsHookEx(_hook))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not disable keyboard remapping.");
        _hook = IntPtr.Zero;
        ClearHeldKeyState();
    }

    private void EnableHook()
    {
        if (_hook != IntPtr.Zero)
            return;
        _hook = SetWindowsHookEx(WhKeyboardLl, _hookCallback, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not enable the keyboard remapping hook.");
        }
    }

    public void Stop()
    {
        RestoreSuppressedModifiers();
        if (_hook != IntPtr.Zero && !UnhookWindowsHookEx(_hook))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not stop the keyboard remapping hook.");

        _hook = IntPtr.Zero;
        _mapping = [];
        _shortcuts = [];
        ClearHeldKeyState();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
            RestoreSuppressedModifiers();
        if (_hook != IntPtr.Zero)
            UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _mapping = [];
        _shortcuts = [];
        ClearHeldKeyState();
    }

    private IntPtr HandleKeyboardEvent(int code, IntPtr message, IntPtr dataPointer)
    {
        if (code < 0)
            return CallNextHookEx(_hook, code, message, dataPointer);

        try
        {
            var data = Marshal.PtrToStructure<KeyboardHookData>(dataPointer);
            if ((data.Flags & (LlkhfInjected | LlkhfLowerIlInjected)) != 0)
                return CallNextHookEx(_hook, code, message, dataPointer);

            var eventType = message.ToInt32();
            if (TryGetModifierKey(data, out var modifierKey, out var isWindowsModifier))
            {
                if (isWindowsModifier)
                    return CallNextHookEx(_hook, code, message, dataPointer);

                var modifierResult = HandleModifierEvent(modifierKey, eventType, code, message, dataPointer);
                if (modifierResult.HasValue)
                    return modifierResult.Value;
            }

            if (eventType is WmKeyUp or WmSysKeyUp)
            {
                if (_shortcutSuppressedKeys.Remove(data.ScanCode))
                    return new IntPtr(1);
                return _suppressedKeys.Remove(data.ScanCode)
                    ? new IntPtr(1)
                    : CallNextHookEx(_hook, code, message, dataPointer);
            }

            if (eventType is not (WmKeyDown or WmSysKeyDown))
                return CallNextHookEx(_hook, code, message, dataPointer);

            if (_shortcutSuppressedKeys.Contains(data.ScanCode))
                return new IntPtr(1);

            if ((data.Flags & 0x01) == 0 &&
                _shortcuts.TryGetValue(data.ScanCode, out var candidates) &&
                TryFindShortcut(candidates, out var shortcut))
            {
                if (SendReplacementShortcut(shortcut.Replacement))
                {
                    _shortcutSuppressedKeys.Add(data.ScanCode);
                    _suppressedModifierKeys.UnionWith(_bufferedModifierKeys);
                    _bufferedModifierKeys.Clear();
                    return new IntPtr(1);
                }

                FlushBufferedModifiers();
                return CallNextHookEx(_hook, code, message, dataPointer);
            }

            if (_shortcuts.Count > 0)
                FlushBufferedModifiers();

            if ((data.Flags & 0x01) != 0 ||
                !_mapping.TryGetValue(data.ScanCode, out var output))
                return CallNextHookEx(_hook, code, message, dataPointer);

            if (_suppressedKeys.Contains(data.ScanCode))
            {
                if (!HasShortcutModifier() && !SendMappedText(output))
                    return CallNextHookEx(_hook, code, message, dataPointer);
                return new IntPtr(1);
            }

            if (HasShortcutModifier())
                return CallNextHookEx(_hook, code, message, dataPointer);

            if (!SendMappedText(output))
                return CallNextHookEx(_hook, code, message, dataPointer);
            _suppressedKeys.Add(data.ScanCode);
            return new IntPtr(1);
        }
        catch
        {
            return CallNextHookEx(_hook, code, message, dataPointer);
        }
    }

    private IntPtr? HandleModifierEvent(
        uint modifierKey,
        int eventType,
        int code,
        IntPtr message,
        IntPtr dataPointer)
    {
        var isDown = eventType is WmKeyDown or WmSysKeyDown;
        var isUp = eventType is WmKeyUp or WmSysKeyUp;
        if (!isDown && !isUp)
            return null;

        if (isDown)
        {
            if (_shortcuts.Count == 0)
                return _forwardedModifierKeys.Contains(modifierKey)
                    ? new IntPtr(1)
                    : CallNextHookEx(_hook, code, message, dataPointer);

            _physicalModifierKeys.Add(modifierKey);
            if (_forwardedModifierKeys.Contains(modifierKey) ||
                _bufferedModifierKeys.Contains(modifierKey))
                return new IntPtr(1);

            _bufferedModifierKeys.Add(modifierKey);
            if (IsModifierHeld(VkLeftControl, VkRightControl) &&
                IsModifierHeld(VkLeftAlt, VkRightAlt))
                FlushBufferedModifiers();
            return new IntPtr(1);
        }

        _physicalModifierKeys.Remove(modifierKey);
        if (_suppressedModifierKeys.Remove(modifierKey))
        {
            _bufferedModifierKeys.Remove(modifierKey);
            return new IntPtr(1);
        }

        if (_bufferedModifierKeys.Contains(modifierKey))
        {
            FlushBufferedModifiers();
            SendVirtualKey(modifierKey, keyUp: true);
            _forwardedModifierKeys.Remove(modifierKey);
            return new IntPtr(1);
        }

        if (_forwardedModifierKeys.Remove(modifierKey))
        {
            SendVirtualKey(modifierKey, keyUp: true);
            return new IntPtr(1);
        }

        return CallNextHookEx(_hook, code, message, dataPointer);
    }

    private bool IsModifierHeld(uint leftKey, uint rightKey) =>
        _physicalModifierKeys.Contains(leftKey) ||
        _physicalModifierKeys.Contains(rightKey) ||
        IsKeyDown((int)leftKey) ||
        IsKeyDown((int)rightKey);

    private bool TryFindShortcut(
        IEnumerable<ShortcutAssignment> candidates,
        out ShortcutAssignment shortcut)
    {
        shortcut = null!;
        if (IsKeyDown((int)VkLeftWindows) || IsKeyDown((int)VkRightWindows))
            return false;

        var pressed = new HashSet<string>(StringComparer.Ordinal);
        AddPressedModifier(pressed, "Control", VkLeftControl, VkRightControl, VkControl);
        AddPressedModifier(pressed, "Alt", VkLeftAlt, VkRightAlt, VkAlt);
        AddPressedModifier(pressed, "Shift", VkLeftShift, VkRightShift, VkShift);

        foreach (var candidate in candidates)
        {
            if (pressed.SetEquals(candidate.Source.Modifiers))
            {
                shortcut = candidate;
                return true;
            }
        }
        return false;
    }

    private void AddPressedModifier(
        HashSet<string> pressed,
        string name,
        uint leftKey,
        uint rightKey,
        uint genericKey)
    {
        if (_physicalModifierKeys.Contains(leftKey) ||
            _physicalModifierKeys.Contains(rightKey) ||
            IsKeyDown((int)leftKey) ||
            IsKeyDown((int)rightKey) ||
            IsKeyDown((int)genericKey))
            pressed.Add(name);
    }

    private bool SendReplacementShortcut(ShortcutChord replacement)
    {
        var heldModifiers = _forwardedModifierKeys
            .Where(_physicalModifierKeys.Contains)
            .ToArray();
        foreach (var modifier in heldModifiers)
            SendVirtualKey(modifier, keyUp: true);

        var outputModifiers = replacement.Modifiers.Select(GetModifierVirtualKey).ToArray();
        var inputs = new List<Input>(outputModifiers.Length * 2 + 2);
        inputs.AddRange(outputModifiers.Select(modifier => CreateVirtualKeyInput(modifier, false)));
        var scanCode = ShortcutScanCodes[replacement.Key];
        inputs.Add(CreateScanCodeInput(scanCode, false));
        inputs.Add(CreateScanCodeInput(scanCode, true));
        inputs.AddRange(outputModifiers.Reverse().Select(modifier => CreateVirtualKeyInput(modifier, true)));

        var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
        if (sent != inputs.Count)
        {
            SendInput(1, [CreateScanCodeInput(scanCode, true)], Marshal.SizeOf<Input>());
            foreach (var modifier in outputModifiers.Reverse())
                SendVirtualKey(modifier, keyUp: true);
            foreach (var modifier in heldModifiers)
                SendVirtualKey(modifier, keyUp: false);
            return false;
        }

        foreach (var modifier in heldModifiers)
            SendVirtualKey(modifier, keyUp: false);
        return true;
    }

    private void FlushBufferedModifiers()
    {
        if (_bufferedModifierKeys.Count == 0)
            return;

        var inputs = _bufferedModifierKeys
            .Select(modifier => CreateVirtualKeyInput(modifier, false))
            .ToArray();
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not forward a held shortcut modifier.");

        _forwardedModifierKeys.UnionWith(_bufferedModifierKeys);
        _bufferedModifierKeys.Clear();
    }

    private static void SendVirtualKey(uint key, bool keyUp)
    {
        var input = CreateVirtualKeyInput(key, keyUp);
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not forward a shortcut modifier.");
    }

    private void RestoreSuppressedModifiers()
    {
        var restore = _bufferedModifierKeys
            .Concat(_suppressedModifierKeys)
            .Distinct()
            .Select(modifier => CreateVirtualKeyInput(modifier, false))
            .ToArray();
        if (restore.Length > 0 &&
            SendInput((uint)restore.Length, restore, Marshal.SizeOf<Input>()) != restore.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not restore held shortcut modifiers.");
    }

    private void ClearHeldKeyState()
    {
        _suppressedKeys.Clear();
        _shortcutSuppressedKeys.Clear();
        _physicalModifierKeys.Clear();
        _bufferedModifierKeys.Clear();
        _forwardedModifierKeys.Clear();
        _suppressedModifierKeys.Clear();
    }

    private static bool TryGetModifierKey(
        KeyboardHookData data,
        out uint modifierKey,
        out bool isWindowsModifier)
    {
        isWindowsModifier = false;
        var extended = (data.Flags & 0x01) != 0;
        modifierKey = data.VirtualKey switch
        {
            0xA2 => VkLeftControl,
            0xA3 => VkRightControl,
            0xA0 => VkLeftShift,
            0xA1 => VkRightShift,
            0xA4 => VkLeftAlt,
            0xA5 => VkRightAlt,
            VkControl => extended ? VkRightControl : VkLeftControl,
            VkShift => data.ScanCode == 0x36 ? VkRightShift : VkLeftShift,
            VkAlt => extended ? VkRightAlt : VkLeftAlt,
            VkLeftWindows => VkLeftWindows,
            VkRightWindows => VkRightWindows,
            _ => 0
        };
        if (modifierKey is VkLeftWindows or VkRightWindows)
        {
            isWindowsModifier = true;
            return true;
        }
        return modifierKey != 0;
    }

    private static Input CreateVirtualKeyInput(uint virtualKey, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                VirtualKey = (ushort)virtualKey,
                Flags = keyUp ? KeyeventfKeyup : 0
            }
        }
    };

    private static Input CreateScanCodeInput(uint scanCode, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                ScanCode = (ushort)scanCode,
                Flags = KeyeventfScancode | (keyUp ? KeyeventfKeyup : 0)
            }
        }
    };

    private static uint GetModifierVirtualKey(string modifier) => modifier switch
    {
        "Control" => VkLeftControl,
        "Alt" => VkLeftAlt,
        "Shift" => VkLeftShift,
        _ => throw new InvalidDataException("A shortcut contains an unsupported modifier.")
    };

    private static ShortcutChord ValidateChord(ShortcutChord chord, bool requireModifier)
    {
        if (chord is null ||
            !ShortcutScanCodes.ContainsKey(chord.Key) ||
            chord.Modifiers is null ||
            chord.Modifiers.Count > 3 ||
            chord.Modifiers.Any(modifier => modifier is not ("Control" or "Alt" or "Shift")) ||
            chord.Modifiers.Distinct(StringComparer.Ordinal).Count() != chord.Modifiers.Count)
            throw new InvalidDataException("A shortcut contains an unsupported key or modifier.");

        var modifiers = new[] { "Control", "Alt", "Shift" }
            .Where(modifier => chord.Modifiers.Contains(modifier, StringComparer.Ordinal))
            .ToArray();
        if ((requireModifier && modifiers.Length == 0) ||
            (modifiers.Contains("Control") && modifiers.Contains("Alt")))
            throw new InvalidDataException(
                requireModifier
                    ? "A source shortcut must include Ctrl, Alt, or Shift; Ctrl+Alt is reserved for AltGr."
                    : "Ctrl+Alt combinations are reserved for AltGr.");
        if (modifiers.Contains("Alt") && chord.Key == "F4")
            throw new InvalidDataException("Alt+F4 is reserved for the Windows close-window shortcut.");

        return new ShortcutChord(chord.Key, modifiers);
    }

    private static bool HasShortcutModifier() =>
        IsKeyDown(0x11) || IsKeyDown(0x12) || IsKeyDown(0x5B) || IsKeyDown(0x5C);

    private static bool IsShiftDown() => IsKeyDown(0x10);
    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    private static bool IsCapsLockOn() => (GetKeyState(0x14) & 1) != 0;

    private static bool SendMappedText(KeyOutput output)
    {
        var shifted = IsShiftDown();
        var capsLock = IsCapsLockOn();
        var value = (shifted, capsLock) switch
        {
            (false, false) => output.Main,
            (false, true) => output.CapsMain,
            (true, false) => output.Shifted,
            _ => output.CapsShifted
        };

        if (value.Length == 0)
            return true;

        var input = new Input[value.Length * 2];
        for (var index = 0; index < value.Length; index++)
        {
            var codeUnit = value[index];
            input[index * 2] = CreateUnicodeInput(codeUnit, false);
            input[index * 2 + 1] = CreateUnicodeInput(codeUnit, true);
        }

        var sent = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
        return sent == input.Length;
    }

    private static Input CreateUnicodeInput(char codeUnit, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                ScanCode = codeUnit,
                Flags = KeyeventfUnicode | (keyUp ? KeyeventfKeyup : 0)
            }
        }
    };

    private sealed record KeyOutput(string Main, string CapsMain, string Shifted, string CapsShifted);

    private delegate IntPtr LowLevelKeyboardProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)]
        public uint Type;

        [FieldOffset(8)]
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}

internal sealed record KeyAssignment(string Id, string Main, string Alt);
internal sealed record ShortcutChord(string Key, IReadOnlyList<string> Modifiers);
internal sealed record ShortcutAssignment(ShortcutChord Source, ShortcutChord Replacement);
