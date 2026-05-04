#pragma warning disable CS1591
namespace Xdp.Net.Tcp;

/// <summary>
/// RFC 793 TCP connection state machine states.
/// </summary>
public enum TcpState
{
    Closed,
    Listen,
    SynSent,
    SynReceived,
    Established,
    FinWait1,
    FinWait2,
    CloseWait,
    Closing,
    LastAck,
    TimeWait
}
