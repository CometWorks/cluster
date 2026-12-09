namespace ClusterPlugin;

/// <summary>
/// SE-2220: the datagram size cap the region link's path MTU (<c>network.regionLink.mtu</c>) puts on the
/// LiteNetLib node links that cross it. Every link runs with MTU discovery off, so a peer sends at most
/// <see cref="Payload"/> bytes of UDP payload, which fits any path MTU of 1072 or more. Only a smaller path
/// MTU needs a cap: <c>MtuOverride</c> (C#) or <c>mtu_override</c> (gateway-rs's lnl) on the senders.
/// </summary>
internal static class LinkMtu
{
    /// <summary>LiteNetLib 1.3.1 <c>NetConstants.InitialMtu</c>, the payload size of a link without MTU discovery.</summary>
    public const int Payload = 1024;

    /// <summary>IPv6 (40) and UDP (8) headers, the larger of the two address families.</summary>
    public const int Headers = 48;

    /// <summary>The smallest path MTU the hosts file accepts (IPv4's minimum datagram).</summary>
    public const int MinPathMtu = 576;

    /// <summary>The UDP payload cap for <paramref name="pathMtu"/>, or 0 when the default payload already fits.</summary>
    public static int Cap(int pathMtu) =>
        pathMtu >= MinPathMtu && pathMtu - Headers < Payload ? pathMtu - Headers : 0;
}
