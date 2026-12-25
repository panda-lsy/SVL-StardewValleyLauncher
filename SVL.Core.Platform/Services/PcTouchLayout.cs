using System.Text.Json;
using System.Text.Json.Serialization;

namespace SVL.Core.Platform.Services;

// Centre coordinates are relative to the surface; diameter is a fraction of its short side.
public sealed record PcTouchKey(string Key, double X, double Y, double Size)
{
    public const string Stick = "Joystick";
    public const string SvlMenu = "SVL";
    public const string MouseLeft = "MouseLeft";
    public const string MouseRight = "MouseRight";
    public const string MouseMiddle = "MouseMiddle";
    public const string MouseWheelUp = "MouseWheelUp";
    public const string MouseWheelDown = "MouseWheelDown";
    [JsonIgnore] public bool IsStick => Key == Stick;
    [JsonIgnore] public bool IsSvlMenu => Key == SvlMenu;
    [JsonIgnore] public bool IsMouse => Key is MouseLeft or MouseRight or MouseMiddle or MouseWheelUp or MouseWheelDown;
    [JsonIgnore] public bool IsDirection => Key is "W" or "A" or "S" or "D";
    public PcTouchKey WithSize(double value) => this with
        { Size = IsStick ? Math.Clamp(value, .20, .55) : Math.Clamp(value, .08, .25) };

    public PcTouchKey WithClampedCenter(double cx, double cy, double width, double height)
    {
        if (width <= 0 || height <= 0) return this;
        var half = Size * Math.Min(width, height) / 2;
        var clampedX = Math.Clamp(cx, half, Math.Max(half, width - half));
        var clampedY = Math.Clamp(cy, half, Math.Max(half, height - half));
        return this with
        {
            X = Math.Clamp(clampedX / width, 0, 1),
            Y = Math.Clamp(clampedY / height, 0, 1)
        };
    }

    [JsonIgnore]
    public string Label => Key switch
    {
        Stick => "摇杆",
        SvlMenu => "SVL",
        MouseLeft => "左键",
        MouseRight => "右键",
        MouseMiddle => "中键",
        MouseWheelUp => "滚轮↑",
        MouseWheelDown => "滚轮↓",
        "Escape" => "Esc", "LeftShift" => "Shift", "LeftControl" => "Ctrl", "LeftAlt" => "Alt",
        "CapsLock" => "Caps", "Delete" => "Del", "Insert" => "Ins",
        "PageUp" => "PgUp", "PageDown" => "PgDn",
        "Up" => "↑", "Down" => "↓", "Left" => "←", "Right" => "→",
        "Back" => "⌫", "Space" => "空格", "Enter" => "↵",
        "OemTilde" => "`", "OemMinus" => "-", "OemPlus" => "=",
        "OemOpenBrackets" => "[", "OemCloseBrackets" => "]", "OemPipe" => "\\",
        "OemSemicolon" => ";", "OemQuotes" => "'",
        "OemComma" => ",", "OemPeriod" => ".", "OemQuestion" => "/",
        ['D', >= '0' and <= '9'] => Key[1..], _ => Key
    };

    public PcKeyBounds Resolve(double width, double height)
    {
        var size = Size * Math.Min(width, height);
        return new(Math.Clamp(X * width - size / 2, 0, width - size),
            Math.Clamp(Y * height - size / 2, 0, height - size), size);
    }
}

public readonly record struct PcKeyBounds(double Left, double Top, double Size)
{
    public bool Contains(double x, double y) =>
        x >= Left && x < Left + Size && y >= Top && y < Top + Size;

    public bool ContainsCircle(double x, double y)
    {
        var dx = x - Left - Size / 2;
        var dy = y - Top - Size / 2;
        return dx * dx + dy * dy <= Size * Size / 4;
    }
}

public sealed record PcTouchLayout(int Schema, string Name, double Opacity, PcTouchKey[] Keys)
{
    public const int MaxKeys = 24;
    public const int MaxBytes = 65536;
    public static IReadOnlyList<string> Choices { get; } =
    [
        "W", "A", "S", "D", "E", "Escape", "X", "C", "M", PcTouchKey.Stick, PcTouchKey.SvlMenu, "F", "Tab", "LeftShift",
        "LeftControl", "Space", "Enter", "Back",
        "D1", "D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9", "D0",
        "B", "G", "H", "I", "J", "K", "L", "N", "O", "P", "Q", "R", "T", "U", "V", "Y", "Z",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        PcTouchKey.MouseLeft, PcTouchKey.MouseRight, PcTouchKey.MouseMiddle,
        PcTouchKey.MouseWheelUp, PcTouchKey.MouseWheelDown,
        "Up", "Down", "Left", "Right",
        "LeftAlt", "CapsLock", "Delete", "Home", "End", "PageUp", "PageDown", "Insert",
        "OemTilde", "OemMinus", "OemPlus", "OemOpenBrackets", "OemCloseBrackets", "OemPipe",
        "OemSemicolon", "OemQuotes", "OemComma", "OemPeriod", "OemQuestion"
    ];

    public static PcTouchLayout Standard(string name = "双手布局") => new(1, name, .65,
    [
        new("W", .145, .58, .14), new("A", .06, .735, .14),
        new("S", .145, .89, .14), new("D", .23, .735, .14),
        new("X", .84, .81, .15), new("C", .93, .73, .16),
        new("Escape", .04, .075, .10), new("Tab", .118, .075, .10),
        new("E", .04, .205, .10), new("T", .118, .205, .10),
        new("M", .778, .075, .10),
        new(PcTouchKey.SvlMenu, .196, .075, .10)
    ]);

    public static PcTouchLayout WithJoystick(string name = "摇杆布局") => new(1, name, .65,
    [
        new(PcTouchKey.Stick, .155, .735, .39),
        .. Standard().Keys.Where(k => !k.IsDirection)
    ]);

    private static readonly PcTouchKey[] LegacyStandardKeys =
    [
        new("W", .145, .58, .14), new("A", .06, .735, .14),
        new("S", .145, .89, .14), new("D", .23, .735, .14),
        new("X", .84, .81, .15), new("C", .93, .73, .16),
        new("E", .84, .59, .13), new("Escape", .93, .49, .12)
    ];

    private static readonly PcTouchKey[] LegacyJoystickKeys =
    [
        new(PcTouchKey.Stick, .155, .735, .39),
        new("X", .84, .81, .15), new("C", .93, .73, .16),
        new("E", .84, .59, .13), new("Escape", .93, .49, .12),
        new("M", .84, .385, .115), new("Tab", .93, .305, .115)
    ];

    private static readonly PcTouchKey[] PreviousStandardKeys =
    [
        new("W", .145, .58, .14), new("A", .06, .735, .14),
        new("S", .145, .89, .14), new("D", .23, .735, .14),
        new("X", .84, .81, .15), new("C", .93, .73, .16),
        new("Escape", .04, .075, .10), new("Tab", .118, .075, .10),
        new("E", .04, .205, .10), new("T", .118, .205, .10),
        new("M", .778, .075, .10)
    ];

    private static readonly PcTouchKey[] PreviousJoystickKeys =
    [
        new(PcTouchKey.Stick, .155, .735, .39),
        .. PreviousStandardKeys.Where(k => !k.IsDirection)
    ];

    internal PcTouchLayout UpgradeLegacyPreset()
    {
        if (Keys.SequenceEqual(LegacyStandardKeys) || Keys.SequenceEqual(PreviousStandardKeys))
            return this with { Keys = Standard(Name).Keys };
        if (Keys.SequenceEqual(LegacyJoystickKeys) || Keys.SequenceEqual(PreviousJoystickKeys))
            return this with { Keys = WithJoystick(Name).Keys };
        return this;
    }

    public int HitTest(double x, double y, double width, double height)
    {
        for (var i = Keys.Length - 1; i >= 0; i--)
        {
            var box = Keys[i].Resolve(width, height);
            if (Keys[i].IsStick || Keys[i].IsSvlMenu ? box.ContainsCircle(x, y) : box.Contains(x, y)) return i;
        }
        return -1;
    }

    public void Validate()
    {
        if (Schema != 1 || string.IsNullOrWhiteSpace(Name) || Name.Length > 32 ||
            Name.Any(char.IsControl) || !double.IsFinite(Opacity) || Opacity is < .2 or > 1 ||
            Keys is not { Length: >= 1 and <= MaxKeys })
            throw new InvalidDataException("无效的键位配置：请检查格式版本、名称、透明度和按键数量。");

        var used = new HashSet<string>();
        foreach (var k in Keys)
        {
            if (k is null || !Choices.Contains(k.Key) || !used.Add(k.Key) ||
                !double.IsFinite(k.X) || !double.IsFinite(k.Y) || !double.IsFinite(k.Size) ||
                k.X is < 0 or > 1 || k.Y is < 0 or > 1 || k.WithSize(k.Size).Size != k.Size)
                throw new InvalidDataException("按键重复、不受支持或位置、大小超出范围。");
        }
    }

    public byte[] Export()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this);
    }

    public static async Task<PcTouchLayout> ImportAsync(Stream stream)
    {
        var bytes = new byte[MaxBytes + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length > MaxBytes) throw new InvalidDataException("配置不能超过 64 KB。");
        var layout = JsonSerializer.Deserialize<PcTouchLayout>(bytes.AsSpan(0, length),
            new JsonSerializerOptions { RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("配置内容为空。");
        layout.Validate();
        return layout;
    }
}

public sealed record PcTouchProfiles(int Active, PcTouchLayout[] Profiles)
{
    public const int Limit = 32;
    [JsonIgnore] public PcTouchLayout Current => Profiles[Active];

    private void Validate()
    {
        if (Profiles is not { Length: >= 1 and <= Limit } || Active < 0 || Active >= Profiles.Length ||
            Profiles.Any(p => p is null) || Profiles.Select(p => p.Name).Distinct().Count() != Profiles.Length)
            throw new InvalidDataException("键位方案数量、名称或当前选择不正确。");
        foreach (var profile in Profiles) profile.Validate();
    }

    public static PcTouchProfiles Load(string path)
    {
        if (!File.Exists(path)) return new(0, [PcTouchLayout.WithJoystick(), PcTouchLayout.Standard()]);
        var data = JsonSerializer.Deserialize<PcTouchProfiles>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("键位方案为空。");
        data.Validate();
        var upgraded = data.Profiles.Select(p => p.UpgradeLegacyPreset()).ToArray();
        return data with { Profiles = upgraded };
    }

    public void Save(string path)
    {
        Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(this));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
