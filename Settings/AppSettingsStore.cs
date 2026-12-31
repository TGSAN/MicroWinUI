using MicroWinUI.Rendering;
using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace MicroWinUI.Settings
{
    /// <summary>
    /// exe 同级目录下 settings.json 持久化仓库（顶层包含 settings 与 status 字段）
    /// </summary>
    public sealed class AppSettingsStore
    {
        private static readonly Lazy<AppSettingsStore> LazyInstance = new Lazy<AppSettingsStore>(
            () => new AppSettingsStore(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json")));

        public static AppSettingsStore Instance => LazyInstance.Value;

        public event EventHandler SettingsChanged;
        public event EventHandler StatusChanged;

        private readonly object _syncLock = new object();
        private readonly string _filePath;
        private AppSettingsDocument _document;
        private string _lastSerializedStatusJson = string.Empty;

        public string FilePath => _filePath;

        public AppSettingsStore(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("settings.json 路径不能为空", nameof(filePath));

            _filePath = filePath;
            LoadOrInitialize();
        }

        private void LoadOrInitialize()
        {
            lock (_syncLock)
            {
                if (File.Exists(_filePath))
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(_filePath);
                        int offset = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
                        using (var ms = new MemoryStream(bytes, offset, bytes.Length - offset))
                        {
                            var ser = new DataContractJsonSerializer(typeof(AppSettingsDocument), new DataContractJsonSerializerSettings
                            {
                                UseSimpleDictionaryFormat = true
                            });
                            var loaded = ser.ReadObject(ms) as AppSettingsDocument;
                            if (loaded != null)
                            {
                                loaded.EnsureDefaults();
                                _document = loaded;
                                _lastSerializedStatusJson = SerializeObject(_document.Status, indent: false);
                                return;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"读取 settings.json 失败，将回退默认配置: {ex.Message}");
                    }
                }

                _document = new AppSettingsDocument();
                _document.EnsureDefaults();
                _lastSerializedStatusJson = SerializeObject(_document.Status, indent: false);
                SaveToDiskNoLock();
            }
        }

        public AppUserSettings GetSettingsSnapshot()
        {
            lock (_syncLock)
            {
                return _document.Settings.Clone();
            }
        }

        public ToolStatusData GetStatusSnapshot()
        {
            lock (_syncLock)
            {
                return _document.Status.Clone();
            }
        }

        public void ApplyStatusTo(ToolSettingsModel model)
        {
            if (model == null) return;
            lock (_syncLock)
            {
                _document.Status.ApplyToToolSettingsModel(model);
            }
        }

        public bool SaveStatusFrom(ToolSettingsModel model)
        {
            if (model == null) return false;
            bool changed = false;
            lock (_syncLock)
            {
                var nextStatus = ToolStatusData.FromToolSettingsModel(model);
                string nextJson = SerializeObject(nextStatus, indent: false);
                if (!string.Equals(nextJson, _lastSerializedStatusJson, StringComparison.Ordinal))
                {
                    _document.Status = nextStatus;
                    _lastSerializedStatusJson = nextJson;
                    SaveToDiskNoLock();
                    changed = true;
                }
            }
            return changed;
        }

        public void UpdateHotkey(HotkeyAction action, HotkeyBinding binding)
        {
            var cloned = (binding ?? HotkeyBinding.CreateEmpty()).Clone();
            lock (_syncLock)
            {
                switch (action)
                {
                    case HotkeyAction.Screenshot:
                        _document.Settings.ScreenshotHotkey = cloned;
                        break;
                    case HotkeyAction.Pin:
                        _document.Settings.PinHotkey = cloned;
                        break;
                }
                SaveToDiskNoLock();
            }
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UpdateClipboardIncludeUltraHdrJpeg(bool enabled)
        {
            bool changed = false;
            lock (_syncLock)
            {
                if (_document.Settings.ClipboardIncludeUltraHdrJpeg != enabled)
                {
                    _document.Settings.ClipboardIncludeUltraHdrJpeg = enabled;
                    SaveToDiskNoLock();
                    changed = true;
                }
            }
            if (changed)
            {
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void UpdateCrossScreenSdrWhiteNormalization(CrossScreenSdrWhiteNormalizationMode mode)
        {
            string val = AppUserSettings.ModeToConfigString(mode);
            bool changed = false;
            lock (_syncLock)
            {
                if (!string.Equals(_document.Settings.CrossScreenSdrWhiteNormalization, val, StringComparison.Ordinal))
                {
                    _document.Settings.CrossScreenSdrWhiteNormalization = val;
                    SaveToDiskNoLock();
                    changed = true;
                }
            }
            if (changed)
            {
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void UpdateCrossScreenNormalizeHdrMonitors(bool enabled)
        {
            bool changed = false;
            lock (_syncLock)
            {
                if (_document.Settings.CrossScreenNormalizeHdrMonitors != enabled)
                {
                    _document.Settings.CrossScreenNormalizeHdrMonitors = enabled;
                    SaveToDiskNoLock();
                    changed = true;
                }
            }
            if (changed)
            {
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public int GetColorPickerMagnifierScale()
        {
            lock (_syncLock)
            {
                return AppUserSettings.ClampColorPickerMagnifierScale(_document.Settings.ColorPickerMagnifierScale);
            }
        }

        public void UpdateColorPickerMagnifierScale(int scale)
        {
            int clamped = AppUserSettings.ClampColorPickerMagnifierScale(scale);
            bool changed = false;
            lock (_syncLock)
            {
                if (_document.Settings.ColorPickerMagnifierScale != clamped)
                {
                    _document.Settings.ColorPickerMagnifierScale = clamped;
                    SaveToDiskNoLock();
                    changed = true;
                }
            }
            if (changed)
            {
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void ResetSettingsOnly()
        {
            lock (_syncLock)
            {
                _document.Settings = AppUserSettings.CreateDefault();
                SaveToDiskNoLock();
            }
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ResetStatusOnly()
        {
            lock (_syncLock)
            {
                _document.Status = ToolStatusData.CreateDefault();
                _lastSerializedStatusJson = SerializeObject(_document.Status, indent: false);
                SaveToDiskNoLock();
            }
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ResetAll()
        {
            lock (_syncLock)
            {
                _document.Settings = AppUserSettings.CreateDefault();
                _document.Status = ToolStatusData.CreateDefault();
                _lastSerializedStatusJson = SerializeObject(_document.Status, indent: false);
                SaveToDiskNoLock();
            }
            SettingsChanged?.Invoke(this, EventArgs.Empty);
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public HotkeyConflictInfo EvaluateStaticConflict(HotkeyAction action, HotkeyBinding candidate)
        {
            AppUserSettings settingsSnapshot;
            lock (_syncLock)
            {
                settingsSnapshot = _document.Settings.Clone();
            }
            return EvaluateStaticConflictCore(action, candidate, settingsSnapshot);
        }

        public static HotkeyConflictInfo EvaluateStaticConflictCore(
            HotkeyAction action,
            HotkeyBinding candidate,
            AppUserSettings currentSettings)
        {
            if (candidate == null || candidate.IsEmpty)
                return HotkeyConflictInfo.Ok();

            if (!candidate.IsValidCombination)
            {
                return new HotkeyConflictInfo
                {
                    Kind = HotkeyConflictKind.Invalid,
                    Message = "快捷方式应以 Windows 键、Ctrl、Alt 或 Shift 开头，或使用功能键 (F1-F12 / PrtSc)。"
                };
            }

            if (currentSettings != null)
            {
                HotkeyAction otherAction = action == HotkeyAction.Screenshot ? HotkeyAction.Pin : HotkeyAction.Screenshot;
                HotkeyBinding otherBinding = otherAction == HotkeyAction.Screenshot
                    ? currentSettings.ScreenshotHotkey
                    : currentSettings.PinHotkey;
                if (otherBinding != null && !otherBinding.IsEmpty && candidate.EqualsBinding(otherBinding))
                {
                    string otherLabel = otherAction == HotkeyAction.Screenshot ? "截图" : "贴图";
                    return new HotkeyConflictInfo
                    {
                        Kind = HotkeyConflictKind.InternalApp,
                        Message = $"此快捷键已与「{otherLabel}」快捷键冲突。"
                    };
                }
            }

            if (HotkeyBinding.IsKnownSystemReservedHotkey(candidate))
            {
                return new HotkeyConflictInfo
                {
                    Kind = HotkeyConflictKind.SystemReserved,
                    Message = "默认系统快捷键已在使用此快捷键。"
                };
            }

            return HotkeyConflictInfo.Ok();
        }

        private void SaveToDiskNoLock()
        {
            try
            {
                string dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = SerializeObject(_document, indent: true);
                string tmpPath = _filePath + ".tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                if (File.Exists(_filePath))
                {
                    try
                    {
                        File.Replace(tmpPath, _filePath, destinationBackupFileName: null);
                        return;
                    }
                    catch
                    {
                        File.Copy(tmpPath, _filePath, overwrite: true);
                        try { File.Delete(tmpPath); } catch { }
                        return;
                    }
                }

                File.Move(tmpPath, _filePath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"保存 settings.json 失败: {ex.Message}");
            }
        }

        private static string SerializeObject<T>(T value, bool indent)
        {
            var ser = new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true
            });
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, new UTF8Encoding(false), ownsStream: false, indent: indent, indentChars: "  "))
                {
                    ser.WriteObject(writer, value);
                    writer.Flush();
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
