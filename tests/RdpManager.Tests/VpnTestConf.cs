using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>Profilo WireGuard finto (chiavi generate a ogni esecuzione) per le prove del tunnel integrato.</summary>
internal static class VpnTestConf
{
    internal static readonly string Priv = WireGuardKeys.Generate().PrivateKey;
    internal static readonly string Pub = WireGuardKeys.Generate().PublicKey;

    internal static string Conf(string extraPeer = "AllowedIPs = 10.66.0.0/24\nPersistentKeepalive = 25\n") =>
        $"[Interface]\nPrivateKey = {Priv}\nAddress = 10.66.0.7/32\n\n[Peer]\nPublicKey = {Pub}\nEndpoint = 203.0.113.5:51820\n{extraPeer}";
}
