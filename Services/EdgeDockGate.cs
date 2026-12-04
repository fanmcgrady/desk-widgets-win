namespace DeskWidgets.Services;

/// <summary>
/// 贴边两把锁：分辨率抖动期间不换屏/不乱展开；展开后等鼠标进入再允许收起。
/// </summary>
internal sealed class EdgeDockGate
{
    private DateTime _lockUntilUtc = DateTime.MinValue;

    public bool AwaitingEnter { get; private set; }

    public bool IsLocked => DateTime.UtcNow < _lockUntilUtc;

    public void Lock(TimeSpan duration) =>
        _lockUntilUtc = DateTime.UtcNow.Add(duration);

    public void BeginAwaitEnter() => AwaitingEnter = true;

    public void ClearAwait() => AwaitingEnter = false;

    /// <summary>收起后短锁，避免指针还在原面板位置立刻再展开。</summary>
    public void OnCollapsed()
    {
        AwaitingEnter = false;
        Lock(TimeSpan.FromMilliseconds(120));
    }
}
