using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// 全局热键注册与冲突检测管理器（基于隐藏 WinForms NativeWindow 接收 WM_HOTKEY）
    /// </summary>
    public sealed class GlobalHotkeyManager : NativeWindow, IDisposable
    {
        public event EventHandler ScreenshotHotkeyPressed;
        public event EventHandler PinHotkeyPressed;
        public event EventHandler RegistrationStatusesChanged;

        private const int WM_HOTKEY = 0x0312;
        private const int ID_SCREENSHOT = 0x1001;
        private const int ID_PIN = 0x1002;
        private const int ID_PROBE = 0x10FF;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly Dictionary<HotkeyAction, HotkeyConflictInfo> _statuses = new Dictionary<HotkeyAction, HotkeyConflictInfo>
        {
            { HotkeyAction.Screenshot, HotkeyConflictInfo.Ok() },
            { HotkeyAction.Pin, HotkeyConflictInfo.Ok() }
        };

        private AppUserSettings _lastSettings = AppUserSettings.CreateDefault();
        private bool _registeredScreenshot;
        private bool _registeredPin;
        private int _suspendDepth;
        private bool _isDisposed;

        public GlobalHotkeyManager()
        {
            CreateHandle(new CreateParams
            {
                Caption = "MicroWinUI_GlobalHotkeySink"
            });
        }

        public HotkeyConflictInfo GetStatus(HotkeyAction action)
        {
            return _statuses.TryGetValue(action, out var info) ? info : HotkeyConflictInfo.Ok();
        }

        public void Suspend()
        {
            if (_isDisposed) return;
            _suspendDepth++;
            if (_suspendDepth == 1)
            {
                UnregisterAll();
            }
        }

        public void Resume()
        {
            if (_isDisposed || _suspendDepth <= 0) return;
            _suspendDepth--;
            if (_suspendDepth == 0)
            {
                ApplySettingsCore(_lastSettings, raiseEvent: true);
            }
        }

        public void ApplySettings(AppUserSettings settings)
        {
            if (_isDisposed) return;
            _lastSettings = (settings ?? AppUserSettings.CreateDefault()).Clone();
            if (_suspendDepth > 0) return;
            ApplySettingsCore(_lastSettings, raiseEvent: true);
        }

        /// <summary>
        /// 实时探测候选快捷键是否冲突（建议在 Suspend() 期间调用，避免与本程序已注册热键冲突）
        /// </summary>
        public HotkeyConflictInfo ProbeCandidateConflict(HotkeyAction action, HotkeyBinding candidate, AppUserSettings currentSettings)
        {
            var staticCheck = AppSettingsStore.EvaluateStaticConflictCore(action, candidate, currentSettings ?? _lastSettings);
            if (staticCheck.HasConflict)
                return staticCheck;

            if (candidate == null || candidate.IsEmpty || _isDisposed || Handle == IntPtr.Zero)
                return HotkeyConflictInfo.Ok();

            bool ok = RegisterHotKey(Handle, ID_PROBE, candidate.ToWin32Modifiers(), (uint)candidate.VirtualKeyCode);
            if (ok)
            {
                UnregisterHotKey(Handle, ID_PROBE);
                return HotkeyConflictInfo.Ok();
            }

            return new HotkeyConflictInfo
            {
                Kind = HotkeyConflictKind.ExternalOccupied,
                Message = "此快捷键已被系统或其他程序占用。"
            };
        }

        private void ApplySettingsCore(AppUserSettings settings, bool raiseEvent)
        {
            UnregisterAll();
            if (_isDisposed || Handle == IntPtr.Zero || settings == null) return;

            _statuses[HotkeyAction.Screenshot] = TryRegisterOne(
                HotkeyAction.Screenshot,
                ID_SCREENSHOT,
                settings.ScreenshotHotkey,
                settings,
                out _registeredScreenshot);

            _statuses[HotkeyAction.Pin] = TryRegisterOne(
                HotkeyAction.Pin,
                ID_PIN,
                settings.PinHotkey,
                settings,
                out _registeredPin);

            if (raiseEvent)
            {
                RegistrationStatusesChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private HotkeyConflictInfo TryRegisterOne(
            HotkeyAction action,
            int id,
            HotkeyBinding binding,
            AppUserSettings settings,
            out bool registered)
        {
            registered = false;
            if (binding == null || binding.IsEmpty)
            {
                return HotkeyConflictInfo.Ok();
            }

            var staticCheck = AppSettingsStore.EvaluateStaticConflictCore(action, binding, settings);
            if (staticCheck.Kind == HotkeyConflictKind.Invalid ||
                staticCheck.Kind == HotkeyConflictKind.InternalApp)
            {
                return staticCheck;
            }

            bool ok = RegisterHotKey(Handle, id, binding.ToWin32Modifiers(), (uint)binding.VirtualKeyCode);
            registered = ok;

            if (staticCheck.Kind == HotkeyConflictKind.SystemReserved)
            {
                return staticCheck;
            }

            if (!ok)
            {
                return new HotkeyConflictInfo
                {
                    Kind = HotkeyConflictKind.ExternalOccupied,
                    Message = "此快捷键已被系统或其他程序占用。"
                };
            }

            return HotkeyConflictInfo.Ok();
        }

        private void UnregisterAll()
        {
            if (Handle == IntPtr.Zero) return;
            if (_registeredScreenshot)
            {
                try { UnregisterHotKey(Handle, ID_SCREENSHOT); } catch { }
                _registeredScreenshot = false;
            }
            if (_registeredPin)
            {
                try { UnregisterHotKey(Handle, ID_PIN); } catch { }
                _registeredPin = false;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && _suspendDepth == 0 && !_isDisposed)
            {
                int id = m.WParam.ToInt32();
                if (id == ID_SCREENSHOT)
                {
                    ScreenshotHotkeyPressed?.Invoke(this, EventArgs.Empty);
                    return;
                }
                if (id == ID_PIN)
                {
                    PinHotkeyPressed?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            UnregisterAll();
            if (Handle != IntPtr.Zero)
            {
                try { DestroyHandle(); } catch { }
            }
        }
    }
}
