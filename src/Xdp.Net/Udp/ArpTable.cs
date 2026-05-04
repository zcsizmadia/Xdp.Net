using System;
using System.Collections.Concurrent;
using Xdp.Net.Core.Protocols;

namespace Xdp.Net.Udp;

/// <summary>
/// Thread-safe ARP cache mapping IPv4 addresses (host byte order) to
/// <see cref="Mac48"/> link-layer addresses.
///
/// Entries expire after <see cref="EntryTtl"/> to match RFC 1122 § 2.3.2.1.
/// </summary>
internal sealed class ArpTable
{
    public static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(20);

    private readonly record struct Entry(Mac48 Mac, long ExpiresAt);

    private readonly ConcurrentDictionary<uint, Entry> _table = new();

    /// <summary>Add or refresh an ARP entry.</summary>
    public void AddOrUpdate(uint ipHostOrder, Mac48 mac)
    {
        long expires = Environment.TickCount64 + (long)EntryTtl.TotalMilliseconds;
        _table[ipHostOrder] = new Entry(mac, expires);
    }

    /// <summary>
    /// Try to get the MAC for <paramref name="ipHostOrder"/>.
    /// Returns <c>false</c> if the entry is absent or expired.
    /// </summary>
    public bool TryGet(uint ipHostOrder, out Mac48 mac)
    {
        if (_table.TryGetValue(ipHostOrder, out Entry entry) &&
            Environment.TickCount64 < entry.ExpiresAt)
        {
            mac = entry.Mac;
            return true;
        }
        mac = default;
        return false;
    }

    /// <summary>Remove expired entries.</summary>
    public void Purge()
    {
        long now = Environment.TickCount64;
        foreach (var (key, entry) in _table)
        {
            if (now >= entry.ExpiresAt)
            {
                _table.TryRemove(key, out _);
            }
        }
    }
}
