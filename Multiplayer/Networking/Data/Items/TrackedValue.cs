using System;
using System.Collections.Generic;

namespace Multiplayer.Networking.Data.Items;

/// <summary>
/// Non-generic view of a <see cref="TrackedValue{T}"/>, so values of different types can be
/// held in one list and queried every tick without reflection or <c>dynamic</c> dispatch.
/// </summary>
public interface ITrackedValue
{
    string Key { get; }
    bool IsDirty { get; }
    bool ServerAuthoritative { get; }
    object GetValueAsObject();
    void SetValueFromObject(object value);
    void MarkClean();
    string GetDebugString();
}

public class TrackedValue<T> : ITrackedValue
{
    /// <summary>Types that <see cref="ItemUpdateData"/> knows how to serialize.</summary>
    public static readonly HashSet<Type> SupportedTypes =
    [
        typeof(bool), typeof(int), typeof(uint), typeof(float), typeof(string), typeof(double), typeof(byte), typeof(ushort)
    ];

    private T lastSentValue;
    private readonly Func<T> valueGetter;
    private readonly Action<T> valueSetter;
    private readonly Func<T, T, bool> thresholdComparer;
    private readonly bool serverAuthoritative;
    public string Key { get; }

    public TrackedValue(string key, Func<T> valueGetter, Action<T> valueSetter, Func<T, T, bool> thresholdComparer = null, bool serverAuthoritative = false)
    {
        Key = key;
        this.valueGetter = valueGetter;
        this.valueSetter = valueSetter;

        this.thresholdComparer = thresholdComparer ?? DefaultComparer;
        this.serverAuthoritative = serverAuthoritative;

        lastSentValue = valueGetter();
    }

    public bool IsDirty => thresholdComparer(CurrentValue, lastSentValue);

    public bool ServerAuthoritative => serverAuthoritative;

    public T CurrentValue
    {
        get => valueGetter();
        set
        {
            valueSetter(value);
            lastSentValue = value;
        }
    }

    public void MarkClean()
    {
        lastSentValue = CurrentValue;
    }

    public object GetValueAsObject() => CurrentValue;

    public void SetValueFromObject(object value)
    {
        if (value is T typedValue)
        {
            CurrentValue = typedValue;
        }
        else
        {
            throw new ArgumentException($"Value type mismatch. Expected {typeof(T)}, got {value?.GetType()}");
        }
    }

    private static bool DefaultComparer(T current, T last)
    {
        return !EqualityComparer<T>.Default.Equals(current, last);
    }

    public string GetDebugString()
    {
        return $"{Key}: {lastSentValue} -> {CurrentValue}";
    }
}
