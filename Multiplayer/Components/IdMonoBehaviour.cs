using System;
using System.Collections.Generic;
using Multiplayer.Components.Networking;
using Multiplayer.Utils;
using UnityEngine;

namespace Multiplayer.Components;

[DisallowMultipleComponent]
public abstract class IdMonoBehaviour<T, I> : MonoBehaviour where T : struct where I : MonoBehaviour
{
    private static readonly IdPool<T> idPool = new();
    private static readonly Dictionary<T, IdMonoBehaviour<T, I>> indexToObject = [];

    private T _netId;

    public T NetId {
        get => _netId;
        set {
            if (_netId.Equals(value))
                return;

            Unregister();

            if (!value.Equals(default(T)))
                Register(value);
        }
    }

    /// <summary>
    /// Removes this object's current id from the lookup and, where ids are issued locally, returns it to the pool.
    /// Without this, an object that changes id (e.g. an item returned to a client-side cache) or is destroyed
    /// stays reachable under its old id, and later packets for that id are applied to the wrong object.
    /// </summary>
    private void Unregister()
    {
        if (_netId.Equals(default(T)))
            return;

        if (indexToObject.TryGetValue(_netId, out var registered) && ReferenceEquals(registered, this))
            indexToObject.Remove(_netId);

        // Server-authoritative ids are only issued by the host; clients must not recycle them locally
        if (!IsIdServerAuthoritative || NetworkLifecycle.Instance.IsHost())
            idPool.ReleaseId(_netId);

        _netId = default;
    }

    protected abstract bool IsIdServerAuthoritative { get; }

    protected static bool Get(T netId, out IdMonoBehaviour<T, I> obj)
    {
        if (indexToObject.TryGetValue(netId, out obj))
            return true;
        obj = null;
        if ((netId as dynamic).CompareTo(default(T)) != 0)
            Multiplayer.LogDebug(() => $"Got invalid NetId {netId} for {typeof(I).Name}{(NetworkLifecycle.Instance.IsProcessingPacket ? $" while processing packet\r\n{Environment.StackTrace}" : "")}");
        return false;
    }

    protected static bool TryGet(T netId, out IdMonoBehaviour<T, I> obj)
    {
        if (indexToObject.TryGetValue(netId, out obj))
            return true;

        obj = null;
        return false;
    }

    protected virtual void Awake()
    {
        if (IsIdServerAuthoritative && !NetworkLifecycle.Instance.IsHost())
            return;
        Register(idPool.NextId);
    }

    public void Register(T id)
    {
        if (!_netId.Equals(default(T)) && !_netId.Equals(id))
            Unregister();

        _netId = id;
        indexToObject[id] = this;
    }

    /// <summary>
    /// Issues a fresh id from the local pool. For server-authoritative types this must only be called on the host.
    /// </summary>
    public void AssignNewId()
    {
        Register(idPool.NextId);
    }

    protected virtual void OnDestroy()
    {
        if (UnloadWatcher.isQuitting)
            return;

        if (UnloadWatcher.isUnloading)
        {
            idPool.Reset();
            indexToObject.Clear();
            return;
        }

        Unregister();
    }
}
