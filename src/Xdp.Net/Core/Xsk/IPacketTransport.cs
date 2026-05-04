using System;
using System.Net.NetworkInformation;

namespace Xdp.Net.Core.Xsk;

/// <summary>
/// Delegate invoked for each received raw Ethernet frame.
/// The span is only valid for the duration of the callback.
/// </summary>
public delegate void PacketHandler(ReadOnlySpan<byte> frame);

/// <summary>
/// Abstraction over a raw L2 packet transport (e.g. AF_XDP socket).
/// Allows the UDP/TCP stacks to be unit-tested against an in-memory
/// loopback transport without requiring kernel privileges.
/// </summary>
public interface IPacketTransport : IDisposable
{
    /// <summary>MAC address used as the source for outbound frames.</summary>
    PhysicalAddress MacAddress { get; }

    /// <summary>
    /// Enqueue a raw Ethernet frame for transmission.
    /// </summary>
    /// <returns><c>true</c> if accepted; <c>false</c> if no buffer/slot available.</returns>
    bool Send(ReadOnlySpan<byte> frameData);

    /// <summary>
    /// Process pending received frames by invoking <paramref name="handler"/>
    /// for each. Returns the number of frames processed.
    /// </summary>
    int Receive(PacketHandler handler);
}
