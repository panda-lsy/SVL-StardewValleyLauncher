namespace SVL.Core.Platform.Services;

[Flags]
public enum PcMovement { None = 0, Up = 1, Right = 2, Down = 4, Left = 8 }

public readonly record struct PcStickPosition(double X, double Y, PcMovement Movement)
{
    public static PcStickPosition FromTouch(PcKeyBounds box, double x, double y)
    {
        if (box.Size <= 0) return default;
        var dx = (x - box.Left) * 2 / box.Size - 1;
        var dy = (y - box.Top) * 2 / box.Size - 1;
        var radius = Math.Sqrt(dx * dx + dy * dy);
        if (radius < .2) return default;
        // The boundary for an eighth-turn sector is sin(22.5°).
        const double edge = .38268343236509;
        var movement = PcMovement.None;
        if (Math.Abs(dx) >= radius * edge) movement |= dx < 0 ? PcMovement.Left : PcMovement.Right;
        if (Math.Abs(dy) >= radius * edge) movement |= dy < 0 ? PcMovement.Up : PcMovement.Down;
        var scale = Math.Max(1, radius);
        return new(dx / scale, dy / scale, movement);
    }
}

/// <summary>Touch ownership is stable across Android pointer-index changes. A key never becomes a mouse click.</summary>
public sealed class PcTouchInput(PcTouchLayout layout)
{
    private PcTouchLayout _layout = layout;
    private readonly Dictionary<int, int> _owners = [];
    private int _stickId = -1;
    public int MouseId { get; private set; } = -1;
    public PcStickPosition Stick { get; private set; }
    public bool Held(int index) => _owners.ContainsValue(index);
    public bool OwnsKey(int id) => _owners.ContainsKey(id);

    public void UpdateLayout(PcTouchLayout next) => _layout = next;

    public void Begin(int id, double x, double y, double width, double height, bool keysEnabled = true)
    {
        if (id == MouseId || OwnsKey(id)) return;
        var hit = keysEnabled ? _layout.HitTest(x, y, width, height) : -1;
        if (hit < 0)
        {
            if (MouseId < 0) MouseId = id;
            return;
        }
        if (_layout.Keys[hit].IsStick)
        {
            if (_stickId >= 0) return;
            _stickId = id;
            Stick = PcStickPosition.FromTouch(_layout.Keys[hit].Resolve(width, height), x, y);
        }
        _owners[id] = hit;
    }

    public bool Move(int id, double x, double y, double width, double height)
    {
        if (!_owners.TryGetValue(id, out var previous)) return false;
        if (_stickId == id)
        {
            var next = PcStickPosition.FromTouch(_layout.Keys[previous].Resolve(width, height), x, y);
            if (next == Stick) return false;
            Stick = next;
            return true;
        }
        if (previous >= 0 && !_layout.Keys[previous].IsDirection) return false;
        var hit = _layout.HitTest(x, y, width, height);
        if (hit >= 0 && !_layout.Keys[hit].IsDirection) hit = -1;
        if (hit == previous) return false;
        _owners[id] = hit;
        return true;
    }

    public void End(int id)
    {
        _owners.Remove(id);
        if (_stickId == id) { _stickId = -1; Stick = default; }
        if (MouseId == id) MouseId = -1;
    }

    public void Reset()
    {
        _owners.Clear();
        MouseId = _stickId = -1;
        Stick = default;
    }
}
