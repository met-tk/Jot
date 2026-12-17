using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Windows.System;
using Windows.UI.Core;

namespace Journal.Controls;

internal enum EditorKeySound { Click, Special, Enter }

/// <summary>
/// 仅在正文聚焦期间接收前台键盘的按下和松开消息。IME 即使消费了 XAML 按键事件，
/// 仍能收到对应的 WM_INPUT。保留系统的正常消息分发，不保存输入内容。
/// </summary>
internal sealed class EditorKeyboardInput(Action<VirtualKey, bool> onKeyFeedback)
{
    private const uint WmInput = 0x00FF;
    private const uint WmNcDestroy = 0x0082;
    private const uint RidInput = 0x10000003;
    private const uint RimTypeKeyboard = 1;
    private const uint RidevRemove = 1;
    private const ushort RiKeyBreak = 1;
    private const ushort RiKeyE0 = 2;
    private const ushort RiKeyE1 = 4;
    private const nuint SubclassId = 102;

    // Windows 每个进程仅允许一个同类原始输入目标。静态委托在本机回调期间保持存活。
    private static readonly SubclassProc WindowProc = OnWindowMessage;
    private static EditorKeyboardInput? s_active;
    private nint _window;
    // 值表示本次按下是否出现过系统自动重复。无扫描码时才按虚拟键区分。
    private readonly Dictionary<(nint Device, uint ScanCode, ushort Prefix, VirtualKey Fallback), bool> _pressed = new();

    public bool IsActive => s_active == this;

    public bool Start(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (IsActive && hwnd == _window) return true;
        s_active?.Stop();

        if (!SetWindowSubclass(hwnd, WindowProc, SubclassId, 0)) return false;
        // 不使用 INPUTSINK 或 NOLEGACY，既不接收后台输入，也不改变快捷键和输入法行为。
        if (!RegisterKeyboard(hwnd, 0))
        {
            RemoveWindowSubclass(hwnd, WindowProc, SubclassId);
            return false;
        }

        _window = hwnd;
        _pressed.Clear();
        s_active = this;
        return true;
    }

    public void Stop()
    {
        _pressed.Clear();
        if (!IsActive) return;
        s_active = null;
        RegisterKeyboard(0, RidevRemove);
        RemoveWindowSubclass(_window, WindowProc, SubclassId);
        _window = 0;
    }

    private static bool RegisterKeyboard(nint hwnd, uint flags)
    {
        var keyboard = new RawInputDevice { UsagePage = 1, Usage = 6, Flags = flags, Target = hwnd };
        return RegisterRawInputDevices(in keyboard, 1, (uint)Marshal.SizeOf<RawInputDevice>());
    }

    private static nint OnWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (s_active is { } input && input._window == hwnd)
        {
            if (message == WmNcDestroy)
                input.Stop();
            else if (message == WmInput && (wParam & 0xff) == 0 && GetForegroundWindow() == hwnd)
            {
                try
                {
                    input.ProcessInput(lParam);
                }
                catch (Exception ex)
                {
                    // 托管异常不能穿过原生窗口回调。后续按键回退到 XAML 事件。
                    System.Diagnostics.Debug.WriteLine($"[EditorKeyboardInput] {ex.GetType().Name}");
                    input.Stop();
                }
            }
        }

        // 前台 WM_INPUT 需要由默认窗口过程完成清理。
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void ProcessInput(nint handle)
    {
        uint size = (uint)Marshal.SizeOf<RawInput>();
        uint headerSize = (uint)Marshal.SizeOf<RawInputHeader>();
        uint bytes = GetRawInputData(handle, RidInput, out var input, ref size, headerSize);
        if (bytes == uint.MaxValue || bytes < headerSize + 16 || input.Header.Type != RimTypeKeyboard)
            return;

        ProcessRawKey(input.Header.Device, input.MakeCode, input.Flags, (VirtualKey)input.VKey);
    }

    internal void ProcessRawKey(nint device, ushort makeCode, ushort flags, VirtualKey key)
    {
        if (makeCode == 0xff || (uint)key is 0 or >= 0xff) return;
        ProcessKey(device, makeCode, (ushort)(flags & (RiKeyE0 | RiKeyE1)), key, (flags & RiKeyBreak) != 0);
    }

    internal void ProcessPreviewKey(VirtualKey key, CorePhysicalKeyStatus status)
    {
        if (IsActive || key == VirtualKey.None) return;
        ProcessKey(0, status.ScanCode, status.IsExtendedKey ? RiKeyE0 : (ushort)0, key,
            status.IsKeyReleased, status.WasKeyDown, status.RepeatCount);
    }

    private void ProcessKey(nint device, uint scanCode, ushort prefix, VirtualKey key,
        bool isRelease, bool wasKeyDown = false, uint repeatCount = 1)
    {
        var id = (device, scanCode, prefix, scanCode == 0 ? key : VirtualKey.None);
        if (isRelease)
        {
            // 短按仍只响一次。长按松开时响一次，忽略失焦前按下的键和重复松开。
            if (_pressed.Remove(id, out bool repeated) && repeated)
                onKeyFeedback(key, true);
        }
        else if (_pressed.ContainsKey(id))
        {
            _pressed[id] = true;
        }
        else if (!wasKeyDown)
        {
            _pressed.Add(id, repeatCount > 1);
            onKeyFeedback(key, false);
        }
    }

    internal static EditorKeySound GetSound(VirtualKey key, bool composing) => key switch
    {
        VirtualKey.Enter when !composing => EditorKeySound.Enter,
        VirtualKey.Space or VirtualKey.Back or VirtualKey.Delete or VirtualKey.Tab => EditorKeySound.Special,
        _ => EditorKeySound.Click
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader
    {
        public uint Type, Size;
        public nint Device;
        public nuint WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInput
    {
        public RawInputHeader Header;
        public ushort MakeCode, Flags, Reserved, VKey;
        public uint Message, ExtraInformation;
        // RAWINPUT 数据联合体的最大成员 RAWMOUSE 占 24 字节，RAWKEYBOARD 占 16 字节。
        private uint _padding1, _padding2;
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(in RawInputDevice device, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint handle, uint command, out RawInput input, ref uint size, uint headerSize);
}
