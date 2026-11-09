using System;
using System.Collections.Generic;
using UnityEngine;

namespace AdminQoL.LightweightXRay;

internal static class ZoneSaviorCreatorLookup
{
    private const string RequestRpcName = "sighsorry.ZoneSavior_CreatorNameLookupRequest";
    private const string ResponseRpcName = "sighsorry.ZoneSavior_CreatorNameLookupResponse";
    // Version 1 servers could return an account alias belonging to a different
    // character. Only version 2 guarantees a directly observed character name.
    private const int ProtocolVersion = 2;
    private const int MinimumResponseBytes = 34;
    private const int MaximumResponseBytes = 512;
    private const int MaximumNameLength = 128;
    private const int MaximumCachedNames = 256;
    private const int MaximumNegativeEntries = 256;
    private const float RequestTimeoutSeconds = 4f;
    private const float MinimumRequestIntervalSeconds = 1f;
    private const float NegativeCacheSeconds = 60f;
    private const float NameCacheSeconds = 60f;
    private const float RateLimitBackoffSeconds = 5f;
    private const float ServerErrorBackoffSeconds = 15f;
    private const float TimeoutRetryBackoffSeconds = 5f;
    private const int MaximumTimeoutsBeforeDisable = 2;

    private static readonly Dictionary<long, CachedName> NamesByPlayerId = new();
    private static readonly Queue<long> CachedNameOrder = new();
    private static readonly Dictionary<long, float> NegativeUntilByPlayerId = new();

    private static ZNet? _sessionZNet;
    private static ZRoutedRpc? _sessionRoutedRpc;
    private static long _sessionWorldUid;
    private static long _sessionServerUid;
    private static ZRoutedRpc? _responseRegisteredRoutedRpc;
    private static bool _responseRegistrationSucceeded;
    private static PendingRequest? _pendingRequest;
    private static long _nextRequestId = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);
    private static float _nextRequestTime;
    private static float _retryAfterTime;
    private static int _consecutiveTimeouts;
    private static bool _disabledForSession;

    private enum ResponseStatus
    {
        Success = 0,
        UnsupportedVersion = 1,
        MalformedRequest = 2,
        Unauthorized = 3,
        RateLimited = 4,
        WorldMismatch = 5,
        ServerError = 6
    }

    internal static void Update()
    {
        if (!TryGetLookupSession(
                out ZNet znet,
                out ZRoutedRpc routedRpc,
                out long worldUid,
                out long serverUid))
        {
            if (_sessionZNet != null || _sessionRoutedRpc != null)
            {
                ResetSession();
            }

            return;
        }

        if (!ReferenceEquals(_sessionZNet, znet) ||
            !ReferenceEquals(_sessionRoutedRpc, routedRpc) ||
            _sessionWorldUid != worldUid ||
            _sessionServerUid != serverUid)
        {
            ResetSession();
            _sessionZNet = znet;
            _sessionRoutedRpc = routedRpc;
            _sessionWorldUid = worldUid;
            _sessionServerUid = serverUid;
        }

        EnsureResponseRegistered(routedRpc);

        float now = Time.realtimeSinceStartup;
        if (_pendingRequest is { } pending && now >= pending.Deadline)
        {
            _pendingRequest = null;
            _consecutiveTimeouts++;
            if (_consecutiveTimeouts >= MaximumTimeoutsBeforeDisable)
            {
                _disabledForSession = true;
            }
            else
            {
                // Allow one delayed-registration retry, then stop for the session so
                // a missing or older ZoneSavior cannot create recurring RPC noise.
                _retryAfterTime = now + TimeoutRetryBackoffSeconds;
            }
        }
    }

    internal static void ResetSession()
    {
        _sessionZNet = null;
        _sessionRoutedRpc = null;
        _sessionWorldUid = 0L;
        _sessionServerUid = 0L;
        _pendingRequest = null;
        _nextRequestTime = 0f;
        _retryAfterTime = 0f;
        _consecutiveTimeouts = 0;
        _disabledForSession = false;
        NamesByPlayerId.Clear();
        CachedNameOrder.Clear();
        NegativeUntilByPlayerId.Clear();
    }

    internal static bool TryResolve(long playerId, out string name)
    {
        name = string.Empty;
        if (playerId == 0L)
        {
            return false;
        }

        Update();
        float now = Time.realtimeSinceStartup;
        if (NamesByPlayerId.TryGetValue(playerId, out CachedName cachedName) && now < cachedName.ExpiresAt)
        {
            name = cachedName.Name;
            return true;
        }

        if (NegativeUntilByPlayerId.TryGetValue(playerId, out float negativeUntil))
        {
            if (now < negativeUntil)
            {
                return false;
            }

            NegativeUntilByPlayerId.Remove(playerId);
        }

        if (_sessionRoutedRpc == null ||
            !_responseRegistrationSucceeded ||
            _disabledForSession ||
            _pendingRequest != null ||
            now < _nextRequestTime ||
            now < _retryAfterTime)
        {
            return false;
        }

        SendRequest(playerId, now);
        return false;
    }

    private static bool TryGetLookupSession(
        out ZNet znet,
        out ZRoutedRpc routedRpc,
        out long worldUid,
        out long serverUid)
    {
        znet = null!;
        routedRpc = null!;
        worldUid = 0L;
        serverUid = 0L;

        try
        {
            ZNet? currentZNet = ZNet.instance;
            ZRoutedRpc? currentRoutedRpc = ZRoutedRpc.instance;
            if (currentZNet == null || currentRoutedRpc == null)
            {
                return false;
            }

            long currentWorldUid = currentZNet.GetWorldUID();
            if (currentWorldUid == 0L)
            {
                return false;
            }

            long currentServerUid;
            if (currentZNet.IsServer())
            {
                currentServerUid = ZDOMan.GetSessionID();
            }
            else
            {
                ZNetPeer? serverPeer = currentZNet.GetServerPeer();
                if (serverPeer == null || !serverPeer.IsReady())
                {
                    return false;
                }

                currentServerUid = serverPeer.m_uid;
            }

            if (currentServerUid == 0L)
            {
                return false;
            }

            znet = currentZNet;
            routedRpc = currentRoutedRpc;
            worldUid = currentWorldUid;
            serverUid = currentServerUid;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureResponseRegistered(ZRoutedRpc routedRpc)
    {
        if (ReferenceEquals(_responseRegisteredRoutedRpc, routedRpc))
        {
            if (!_responseRegistrationSucceeded)
            {
                _disabledForSession = true;
            }

            return;
        }

        _responseRegisteredRoutedRpc = routedRpc;
        _responseRegistrationSucceeded = false;
        try
        {
            routedRpc.Register<ZPackage>(ResponseRpcName, HandleResponse);
            _responseRegistrationSucceeded = true;
        }
        catch
        {
            // A hash/handler collision must not affect the inspector or other mods.
            _disabledForSession = true;
        }
    }

    private static void SendRequest(long playerId, float now)
    {
        ZRoutedRpc? routedRpc = _sessionRoutedRpc;
        if (routedRpc == null)
        {
            return;
        }

        long requestId = NextRequestId();
        ZPackage request = new();
        request.Write(ProtocolVersion);
        request.Write(requestId);
        request.Write(_sessionWorldUid);
        request.Write(playerId);

        _pendingRequest = new PendingRequest(
            requestId,
            _sessionWorldUid,
            playerId,
            now + RequestTimeoutSeconds);
        _nextRequestTime = now + MinimumRequestIntervalSeconds;

        try
        {
            // This public overload targets the current server internally; it avoids a
            // direct reference to Valheim's private GetServerPeerID helper.
            routedRpc.InvokeRoutedRPC(RequestRpcName, request);
        }
        catch
        {
            _pendingRequest = null;
            _disabledForSession = true;
        }
    }

    private static void HandleResponse(long sender, ZPackage? response)
    {
        if (response == null ||
            _pendingRequest is not { } pending ||
            Time.realtimeSinceStartup >= pending.Deadline ||
            sender == 0L ||
            sender != _sessionServerUid ||
            !TryGetLookupSession(out ZNet znet, out ZRoutedRpc routedRpc, out long worldUid, out long serverUid) ||
            !ReferenceEquals(_sessionZNet, znet) ||
            !ReferenceEquals(_sessionRoutedRpc, routedRpc) ||
            worldUid != pending.WorldUid ||
            serverUid != sender)
        {
            return;
        }

        if (!TryReadResponse(response, pending, out ResponseStatus status, out string name))
        {
            // Leave the correlated request pending; timeout handling disables an
            // incompatible or malformed endpoint without retry spam.
            return;
        }

        _pendingRequest = null;
        _consecutiveTimeouts = 0;
        if (status != ResponseStatus.Success)
        {
            HandleFailureStatus(status);
        }
        else if (name.Length != 0)
        {
            RememberName(pending.PlayerId, name);
        }
        else
        {
            RememberNegative(pending.PlayerId, Time.realtimeSinceStartup + NegativeCacheSeconds);
        }
    }

    private static bool TryReadResponse(ZPackage response, PendingRequest pending, out ResponseStatus status, out string name)
    {
        status = ResponseStatus.ServerError;
        name = string.Empty;
        if (response.Size() < MinimumResponseBytes || response.Size() > MaximumResponseBytes)
        {
            return false;
        }

        try
        {
            int version = response.ReadInt();
            long requestId = response.ReadLong();
            long responseWorldUid = response.ReadLong();
            int rawStatus = response.ReadInt();
            long playerId = response.ReadLong();
            bool found = response.ReadBool();
            string rawName = response.ReadString();
            if (version != ProtocolVersion ||
                requestId != pending.RequestId ||
                responseWorldUid != pending.WorldUid ||
                playerId != pending.PlayerId ||
                rawStatus < (int)ResponseStatus.Success ||
                rawStatus > (int)ResponseStatus.ServerError ||
                response.GetPos() != response.Size())
            {
                return false;
            }

            status = (ResponseStatus)rawStatus;
            if (status != ResponseStatus.Success)
            {
                if (found || rawName.Length != 0)
                {
                    return false;
                }

                return true;
            }

            if (found)
            {
                if (!IsValidName(rawName))
                {
                    return false;
                }

                name = rawName.Trim();
            }
            else
            {
                if (rawName.Length != 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void HandleFailureStatus(ResponseStatus status)
    {
        float now = Time.realtimeSinceStartup;
        switch (status)
        {
            case ResponseStatus.RateLimited:
                _retryAfterTime = now + RateLimitBackoffSeconds;
                break;
            case ResponseStatus.ServerError:
                _retryAfterTime = now + ServerErrorBackoffSeconds;
                break;
            default:
                _disabledForSession = true;
                break;
        }
    }

    private static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength)
        {
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void RememberName(long playerId, string name)
    {
        if (!NamesByPlayerId.ContainsKey(playerId))
        {
            while (NamesByPlayerId.Count >= MaximumCachedNames && CachedNameOrder.Count > 0)
            {
                NamesByPlayerId.Remove(CachedNameOrder.Dequeue());
            }

            CachedNameOrder.Enqueue(playerId);
        }

        NamesByPlayerId[playerId] = new CachedName(name, Time.realtimeSinceStartup + NameCacheSeconds);
        NegativeUntilByPlayerId.Remove(playerId);
    }

    private static void RememberNegative(long playerId, float expiresAt)
    {
        if (!NegativeUntilByPlayerId.ContainsKey(playerId) &&
            NegativeUntilByPlayerId.Count >= MaximumNegativeEntries)
        {
            RemoveEarliestNegativeEntry();
        }

        NegativeUntilByPlayerId[playerId] = expiresAt;
    }

    private static void RemoveEarliestNegativeEntry()
    {
        long earliestPlayerId = 0L;
        float earliestExpiry = float.PositiveInfinity;
        foreach (KeyValuePair<long, float> entry in NegativeUntilByPlayerId)
        {
            if (entry.Value < earliestExpiry)
            {
                earliestPlayerId = entry.Key;
                earliestExpiry = entry.Value;
            }
        }

        if (earliestPlayerId != 0L)
        {
            NegativeUntilByPlayerId.Remove(earliestPlayerId);
        }
    }

    private static long NextRequestId()
    {
        unchecked
        {
            _nextRequestId++;
            if (_nextRequestId == 0L)
            {
                _nextRequestId = 1L;
            }

            return _nextRequestId;
        }
    }

    private readonly struct CachedName
    {
        internal CachedName(string name, float expiresAt)
        {
            Name = name;
            ExpiresAt = expiresAt;
        }

        internal string Name { get; }
        internal float ExpiresAt { get; }
    }

    private readonly struct PendingRequest
    {
        internal PendingRequest(long requestId, long worldUid, long playerId, float deadline)
        {
            RequestId = requestId;
            WorldUid = worldUid;
            PlayerId = playerId;
            Deadline = deadline;
        }

        internal long RequestId { get; }
        internal long WorldUid { get; }
        internal long PlayerId { get; }
        internal float Deadline { get; }
    }
}
