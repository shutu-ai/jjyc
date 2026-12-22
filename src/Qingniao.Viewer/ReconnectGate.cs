using System.Runtime.Versioning;

namespace Qingniao.Viewer;

/// <summary>
/// 重连的门闸(M3A-T15 审查修复轮1):会话视图的导航(「断开并返回」/ 关窗回列表)即<b>换代</b>——
/// 换代后的一切待决重连动作作废。纯代次计数、GUI 无关,可无窗测试。
/// <para><b>启动闸</b>:会话收场处理(<c>EndSessionOnUiThreadAsync</c>)跨 <c>await</c> 让出界面线程(旧会话
/// 释放在先),让出期间用户可能已导航离开——让出前 <see cref="CaptureForSessionEnd"/>、恢复后
/// <see cref="MayAutoStart"/> 仅当代次未变才允许自动重连。否则会在列表页背后偷起重连,成功后还会把用户
/// 拽回会话视图( stealth-reconnect)。</para>
/// <para><b>交付闸</b>:重拨缝在拨号开始时 <see cref="CaptureForDial"/>;交付
/// (<see cref="ReconnectSupervisor.Reconnected"/>)时 <see cref="IsDialStale"/> 已换代即过期——调用方已不在
/// 会话视图,拨号交付的会话句柄须就地释放(R2①:无人接管的句柄即泄漏),不采用、不导航。</para>
/// <para><b>线程</b>:_generation 只在界面线程读写(换代与两处裁决都在界面线程);_dialGeneration 只由重拨
/// 线程写(监理单飞:同一时刻至多一次拨号)、界面线程读——单写者 + int 原子读写,无需加锁。</para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ReconnectGate
{
    private int _generation;

    private int _dialGeneration = -1;

    /// <summary>离开会话视图(回列表):换代——在途与待决的重连动作自此作废。</summary>
    public void LeaveSessionView() => _generation++;

    /// <summary>会话收场处理让出界面线程之前捕获代次(启动闸的第一半)。</summary>
    public int CaptureForSessionEnd() => _generation;

    /// <summary>让出期间代次未变(未被导航换代):自动重连可以启动。</summary>
    public bool MayAutoStart(int capturedGeneration) => _generation == capturedGeneration;

    /// <summary>重拨缝在拨号开始时捕获代次(交付闸的第一半;监理单飞保证同一时刻至多一次拨号在途)。</summary>
    public void CaptureForDial() => _dialGeneration = _generation;

    /// <summary>交付时代次已变(重拨期间用户导航离开):交付过期——不得采用、不得导航,句柄就地释放。</summary>
    public bool IsDialStale() => _dialGeneration != _generation;
}
