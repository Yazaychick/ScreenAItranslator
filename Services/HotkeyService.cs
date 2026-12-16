using System.Windows.Interop;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed class HotkeyService : IDisposable
{
    public const int ScreenTranslateId = 1001;
    public const int ChatTranslateId = 1002;
    public const int CopyTextId = 1003;

    private readonly HwndSource _source;
    private bool _disposed;

    public event Action? ScreenHotkeyPressed;
    public event Action? ChatHotkeyPressed;
    public event Action? CopyTextHotkeyPressed;

    public HotkeyService()
    {
        var p = new HwndSourceParameters("ScreenTranslatorHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    public (bool ScreenOk, bool ChatOk, bool CopyOk) RegisterHotkeys(
        HotkeyBinding screenHotkey,
        HotkeyBinding chatHotkey,
        HotkeyBinding copyTextHotkey)
    {
        UnregisterAll();
        bool screenOk = NativeMethods.RegisterHotKey(
            _source.Handle,
            ScreenTranslateId,
            screenHotkey.Modifiers | NativeMethods.MOD_NOREPEAT,
            screenHotkey.VirtualKey);

        bool chatOk = NativeMethods.RegisterHotKey(
            _source.Handle,
            ChatTranslateId,
            chatHotkey.Modifiers | NativeMethods.MOD_NOREPEAT,
            chatHotkey.VirtualKey);

        bool copyOk = NativeMethods.RegisterHotKey(
            _source.Handle,
            CopyTextId,
            copyTextHotkey.Modifiers | NativeMethods.MOD_NOREPEAT,
            copyTextHotkey.VirtualKey);

        return (screenOk, chatOk, copyOk);
    }

    public void UnregisterAll()
    {
        NativeMethods.UnregisterHotKey(_source.Handle, ScreenTranslateId);
        NativeMethods.UnregisterHotKey(_source.Handle, ChatTranslateId);
        NativeMethods.UnregisterHotKey(_source.Handle, CopyTextId);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == ScreenTranslateId)
            {
                handled = true;
                ScreenHotkeyPressed?.Invoke();
            }
            else if (id == ChatTranslateId)
            {
                handled = true;
                ChatHotkeyPressed?.Invoke();
            }
            else if (id == CopyTextId)
            {
                handled = true;
                CopyTextHotkeyPressed?.Invoke();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
