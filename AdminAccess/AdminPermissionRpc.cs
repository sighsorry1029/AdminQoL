#nullable enable
using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace ValheimAdminAccess
{
    // Optional direct, read-only query. Register once in ZNet.OnNewConnection per mod.
    // The server advertises support. Clients never try a custom call on a vanilla server.
    internal sealed class AdminPermissionRpc
    {
        private readonly string _query;
        private readonly string _result;
        private readonly ConditionalWeakTable<ZRpc, object> _supported = new();

        internal AdminPermissionRpc(string modId)
        {
            _query = modId + ".AdminQuery.v1";
            _result = modId + ".AdminResult.v1";
        }

        internal void Register(ZNet network, ZNetPeer peer, Action<ZRpc, string, bool> receive)
        {
            ZRpc rpc = peer.m_rpc;
            if (network.IsServer())
            {
                float window = 0f;
                int count = 0;
                rpc.Register<string>(_query, (sender, nonce) =>
                {
                    if (!ReferenceEquals(sender, rpc) || !ReferenceEquals(sender, peer.m_rpc) ||
                        string.IsNullOrEmpty(nonce) || nonce.Length > 80) return;
                    float now = Time.realtimeSinceStartup;
                    if (now >= window) { window = now + 1f; count = 0; }
                    if (++count > 12) return;
                    bool allowed = ServerAdminAccess.TryAuthorize(network, peer, out _);
                    if (rpc.IsConnected()) rpc.Invoke(_result, nonce, allowed);
                });
                rpc.Invoke(_result, string.Empty, false);
                return;
            }

            if (!peer.m_server) return;
            rpc.Register<string, bool>(_result, (sender, nonce, allowed) =>
            {
                if (!ReferenceEquals(network, ZNet.instance) || network.IsServer() || !peer.m_server ||
                    !ReferenceEquals(sender, rpc) || !ReferenceEquals(peer.m_rpc, rpc) || !rpc.IsConnected()) return;
                if (nonce == string.Empty && !allowed)
                {
                    _supported.GetOrCreateValue(rpc);
                    return;
                }
                if (Supports(rpc) && peer.IsReady() && ReferenceEquals(network.GetServerPeer(), peer) &&
                    !string.IsNullOrEmpty(nonce) && nonce.Length <= 80)
                    receive(rpc, nonce, allowed);
            });
        }

        internal bool Supports(ZRpc rpc) => _supported.TryGetValue(rpc, out _);

        internal void Query(ZRpc rpc, string nonce)
        {
            if (!Supports(rpc) || !rpc.IsConnected() || string.IsNullOrEmpty(nonce) || nonce.Length > 80)
                throw new InvalidOperationException("No active admin query channel.");
            rpc.Invoke(_query, nonce);
        }
    }
}
