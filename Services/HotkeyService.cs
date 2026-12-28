using System.Windows.Input;

namespace QueJian.Services;

public enum HotkeyAction
{
    SelectTool,
    RazorTool,
    PlayPause,
    PrevFrame,
    NextFrame,
    PrevKeyframe,
    NextKeyframe,
    SplitAtPlayhead,
    CopySelected,
    PasteAtPlayhead,
    DuplicateSelected,
    DeleteSelected,
    AddMarker,
    PrevMarker,
    NextMarker,
    FreezeFrame,
    Undo,
    Redo,
    ToggleSnap,
    ToggleAutoFill,
    ImportMedia,
    SaveProject,
    OpenExport,
    Snapshot,
    FitZoom,
    PlayReverse,
    PlayStop,
    PlayForward
}

public sealed record HotkeyActionInfo(
    HotkeyAction Action,
    string DisplayName,
    string Category,
    string DefaultGesture);

public sealed class HotkeyService
{
    public static readonly IReadOnlyList<HotkeyActionInfo> AllActions = new List<HotkeyActionInfo>
    {
        new(HotkeyAction.SelectTool, "选择工具", "工具与剪辑", "V"),
        new(HotkeyAction.RazorTool, "剃刀裁切工具", "工具与剪辑", "C"),
        new(HotkeyAction.SplitAtPlayhead, "在播放头处分割", "工具与剪辑", "Ctrl+K"),
        new(HotkeyAction.CopySelected, "复制选中片段到剪贴板", "工具与剪辑", "Ctrl+C"),
        new(HotkeyAction.PasteAtPlayhead, "在播放头粘贴片段", "工具与剪辑", "Ctrl+V"),
        new(HotkeyAction.DuplicateSelected, "原地顺延复制片段", "工具与剪辑", "Ctrl+D"),
        new(HotkeyAction.DeleteSelected, "删除选中片段", "工具与剪辑", "Delete"),
        new(HotkeyAction.AddMarker, "在播放头添加标记点", "工具与剪辑", "M"),
        new(HotkeyAction.PrevMarker, "跳到上一个标记点", "工具与剪辑", "Shift+M"),
        new(HotkeyAction.NextMarker, "跳到下一个标记点", "工具与剪辑", "Alt+M"),
        new(HotkeyAction.FreezeFrame, "定格当前帧为图片片段", "工具与剪辑", "Shift+F"),
        new(HotkeyAction.ToggleSnap, "开关磁性吸附", "工具与剪辑", "S"),
        new(HotkeyAction.ToggleAutoFill, "开关自动填空", "工具与剪辑", "G"),
        new(HotkeyAction.Undo, "撤销上一步", "编辑历史", "Ctrl+Z"),
        new(HotkeyAction.Redo, "重做下一步", "编辑历史", "Ctrl+Y"),
        new(HotkeyAction.PlayPause, "播放 / 暂停", "预览与播放", "Space"),
        new(HotkeyAction.PrevFrame, "上一帧", "预览与播放", "Left"),
        new(HotkeyAction.NextFrame, "下一帧", "预览与播放", "Right"),
        new(HotkeyAction.PrevKeyframe, "跳到上一个关键帧", "预览与播放", "Alt+Left"),
        new(HotkeyAction.NextKeyframe, "跳到下一个关键帧", "预览与播放", "Alt+Right"),
        new(HotkeyAction.PlayReverse, "倒放 / 倒放加速", "预览与播放", "J"),
        new(HotkeyAction.PlayStop, "停止播放", "预览与播放", "K"),
        new(HotkeyAction.PlayForward, "正放 / 正放加速", "预览与播放", "L"),
        new(HotkeyAction.FitZoom, "时间轴适配全片", "视图与缩放", "Shift+Z"),
        new(HotkeyAction.ImportMedia, "导入媒体文件", "文件与导出", "Ctrl+O"),
        new(HotkeyAction.SaveProject, "保存工程文件", "文件与导出", "Ctrl+S"),
        new(HotkeyAction.OpenExport, "打开导出窗口", "文件与导出", "Ctrl+E"),
        new(HotkeyAction.Snapshot, "截取原画质帧", "文件与导出", "F12")
    };

    private readonly Dictionary<HotkeyAction, string> _bindings = new();

    public HotkeyService()
    {
        ResetToDefaults();
    }

    public void ResetToDefaults()
    {
        _bindings.Clear();
        foreach (var info in AllActions)
            _bindings[info.Action] = info.DefaultGesture;
    }

    public void LoadFromDictionary(Dictionary<string, string>? saved)
    {
        ResetToDefaults();
        if (saved == null) return;

        foreach (var kv in saved)
        {
            if (Enum.TryParse<HotkeyAction>(kv.Key, ignoreCase: true, out var action) &&
                !string.IsNullOrWhiteSpace(kv.Value) &&
                TryParseGesture(kv.Value, out var mods, out var key))
            {
                _bindings[action] = FormatGesture(mods, key);
            }
        }
    }

    public Dictionary<string, string> ToDictionary()
    {
        var dict = new Dictionary<string, string>();
        foreach (var kv in _bindings)
            dict[kv.Key.ToString()] = kv.Value;
        return dict;
    }

    public string GetBindingText(HotkeyAction action)
    {
        if (_bindings.TryGetValue(action, out var g)) return g;
        var def = AllActions.FirstOrDefault(a => a.Action == action);
        return def?.DefaultGesture ?? string.Empty;
    }

    /// <summary>
    /// Sets the binding for an action. If another action already uses this gesture,
    /// clears the conflicting binding and returns that displaced action.
    /// </summary>
    public HotkeyAction? SetBinding(HotkeyAction action, string gesture)
    {
        if (!TryParseGesture(gesture, out var mods, out var key))
            return null;

        string normalized = FormatGesture(mods, key);
        HotkeyAction? conflict = null;

        foreach (var kv in _bindings.ToList())
        {
            if (kv.Key != action && string.Equals(kv.Value, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _bindings[kv.Key] = string.Empty;
                conflict = kv.Key;
            }
        }

        _bindings[action] = normalized;
        return conflict;
    }

    public bool TryMatch(ModifierKeys mods, Key key, out HotkeyAction action)
    {
        action = default;
        if (IsModifierOnlyKey(key)) return false;

        string pressed = FormatGesture(mods, key);
        if (string.IsNullOrWhiteSpace(pressed)) return false;

        foreach (var kv in _bindings)
        {
            if (string.Equals(kv.Value, pressed, StringComparison.OrdinalIgnoreCase))
            {
                action = kv.Key;
                return true;
            }
        }

        // Also treat Backspace as secondary alias for DeleteSelected when DeleteSelected is bound to Delete
        if (mods == ModifierKeys.None && key == Key.Back &&
            string.Equals(GetBindingText(HotkeyAction.DeleteSelected), "Delete", StringComparison.OrdinalIgnoreCase))
        {
            action = HotkeyAction.DeleteSelected;
            return true;
        }

        return false;
    }

    public static bool IsModifierOnlyKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin or
        Key.System or Key.DeadCharProcessed or Key.None;

    public static string FormatGesture(ModifierKeys mods, Key key)
    {
        if (IsModifierOnlyKey(key)) return string.Empty;

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");

        parts.Add(FormatKeyName(key));
        return string.Join("+", parts);
    }

    public static bool TryParseGesture(string? text, out ModifierKeys mods, out Key key)
    {
        mods = ModifierKeys.None;
        key = Key.None;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;

        for (int i = 0; i < tokens.Length - 1; i++)
        {
            switch (tokens[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= ModifierKeys.Control;
                    break;
                case "alt":
                    mods |= ModifierKeys.Alt;
                    break;
                case "shift":
                    mods |= ModifierKeys.Shift;
                    break;
                default:
                    return false;
            }
        }

        var keyToken = tokens[^1];
        key = keyToken.ToLowerInvariant() switch
        {
            "←" => Key.Left,
            "→" => Key.Right,
            "↑" => Key.Up,
            "↓" => Key.Down,
            "del" => Key.Delete,
            "esc" => Key.Escape,
            "enter" => Key.Return,
            "0" => Key.D0,
            "1" => Key.D1,
            "2" => Key.D2,
            "3" => Key.D3,
            "4" => Key.D4,
            "5" => Key.D5,
            "6" => Key.D6,
            "7" => Key.D7,
            "8" => Key.D8,
            "9" => Key.D9,
            _ => Enum.TryParse<Key>(keyToken, ignoreCase: true, out var parsed) ? parsed : Key.None
        };

        return key != Key.None && !IsModifierOnlyKey(key);
    }

    public static string FormatKeyName(Key key) => key switch
    {
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemTilde => "`",
        Key.Return => "Enter",
        Key.Escape => "Esc",
        _ => key.ToString()
    };

    public static string ToDisplaySymbol(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "未绑定";
        return gesture
            .Replace("Left", "←")
            .Replace("Right", "→")
            .Replace("Up", "↑")
            .Replace("Down", "↓")
            .Replace("Delete", "Del");
    }
}
