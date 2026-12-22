using Splatform;

namespace ValheimAdminAccess
{
    // For read-only local UI on servers without a synchronized permission channel.
    // A received list can outlive a grant. Never use it to authorize a server action.
    internal static class LocalAdminAccess
    {
        internal static bool IsLocalAdminOrHost()
        {
            ZNet network = ZNet.instance;
            if (network == null) return false;
            if (network.IsServer()) return !network.IsDedicated();
            if (ZNet.GetConnectionStatus() != ZNet.ConnectionStatus.Connected) return false;

            ZNetPeer peer = network.GetServerPeer();
            if (peer == null || !peer.m_server || !peer.IsReady() ||
                peer.m_rpc == null || !peer.m_rpc.IsConnected()) return false;

            PlatformUserID id = PlatformManager.DistributionPlatform?.LocalUser?.PlatformUserID ?? default;
            return id.IsValid && AdminIdentity.Contains(network.GetAdminList(), id.ToString(),
                ZNet.m_onlineBackend == OnlineBackendType.Steamworks);
        }
    }
}
