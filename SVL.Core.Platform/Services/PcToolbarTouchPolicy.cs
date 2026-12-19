namespace SVL.Core.Platform.Services;

public enum PcToolbarTapAction
{
    None,
    EnterUseMode,
    EnterDescriptionMode
}

/// <summary>
/// 顶部物品栏触控切换策略：
/// - 首次点击未选中槽位：进入使用态（移开虚拟鼠标并清除悬停描述）
/// - 再次点击当前已选中槽位：进入描述态（保留虚拟鼠标在槽位上以显示描述）
/// - 描述态下再次点击同一槽位：切回使用态
/// </summary>
public sealed class PcToolbarTouchPolicy
{
    private bool _wasDown;
    private int _downSlot = -1;
    private int _selectedSlotBeforeDown = -1;
    private int _lastStableSlot = -1;
    private bool _showingDescription;
    private int _descriptionSlot = -1;

    public bool IsShowingDescription => _showingDescription;

    public PcToolbarTapAction Process(bool isDown, int hitSlot, int currentToolIndex, bool hudActive)
    {
        if (!hudActive)
        {
            Reset();
            return PcToolbarTapAction.None;
        }

        if (isDown && !_wasDown)
        {
            _wasDown = true;
            _downSlot = hitSlot;
            _selectedSlotBeforeDown = _lastStableSlot >= 0 ? _lastStableSlot : currentToolIndex;
            return PcToolbarTapAction.None;
        }

        if (!isDown && _wasDown)
        {
            _wasDown = false;
            var downSlot = _downSlot;
            var selectedBeforeDown = _selectedSlotBeforeDown;
            _downSlot = -1;
            _selectedSlotBeforeDown = -1;
            _lastStableSlot = currentToolIndex;

            if (downSlot < 0 || downSlot != hitSlot)
            {
                if (hitSlot < 0)
                {
                    _showingDescription = false;
                    _descriptionSlot = -1;
                }
                return PcToolbarTapAction.None;
            }

            if (selectedBeforeDown == downSlot)
            {
                if (_showingDescription && _descriptionSlot == downSlot)
                {
                    _showingDescription = false;
                    _descriptionSlot = -1;
                    return PcToolbarTapAction.EnterUseMode;
                }

                _showingDescription = true;
                _descriptionSlot = downSlot;
                return PcToolbarTapAction.EnterDescriptionMode;
            }

            _showingDescription = false;
            _descriptionSlot = -1;
            return PcToolbarTapAction.EnterUseMode;
        }

        if (!isDown && !_wasDown)
        {
            _lastStableSlot = currentToolIndex;
        }

        return PcToolbarTapAction.None;
    }

    public void Reset()
    {
        _wasDown = false;
        _downSlot = -1;
        _selectedSlotBeforeDown = -1;
        _lastStableSlot = -1;
        _showingDescription = false;
        _descriptionSlot = -1;
    }
}
