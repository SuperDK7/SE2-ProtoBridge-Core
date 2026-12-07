namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

internal sealed record SnapshotRestoreResult(int RestoredFields, IReadOnlyList<string> FailedRestores);

/// <summary>
/// Records the original vanilla value of every mutated in-memory definition field/property
/// exactly once before mutation (keyed by reference identity) with atomic rollback on failed
/// writes, and restores all baselines plus registered post-restore callbacks on Reset,
/// definition-set pop, profile switch, or plugin unload.
/// </summary>
/// <remarks>
/// Thread-safe. Restore callbacks run <b>outside</b> the internal lock so they may call back into the store.
/// Entries whose restore fails are <b>retained</b> so a vanilla baseline is never silently forgotten;
/// post-restore actions are one-shot (cleared after each <see cref="RestoreAll"/>).
/// </remarks>
internal sealed class VanillaDefinitionSnapshotStore
{
    private readonly Lock _sync = new();

    private readonly Dictionary<(object Target, string MemberName), object?> _snapshots =
        new(SnapshotKeyComparer.Instance);

    private readonly Dictionary<string, Action> _postRestoreActions =
        new(StringComparer.Ordinal);

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _snapshots.Count;
            }
        }
    }

    public void SnapshotMember(object target, string memberName)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        lock (_sync)
        {
            var key = (target, memberName);
            if (_snapshots.ContainsKey(key))
            {
                return;
            }

            _snapshots[key] = BridgeReflectionHelpers.GetMemberValue(target, memberName);
        }
    }

    public void SnapshotAndSet(object target, string memberName, object? newValue)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        lock (_sync)
        {
            var key = (target, memberName);
            var addedSnapshot = false;
            if (!_snapshots.ContainsKey(key))
            {
                _snapshots[key] = BridgeReflectionHelpers.GetMemberValue(target, memberName);
                addedSnapshot = true;
            }

            try
            {
                BridgeReflectionHelpers.SetMemberValue(target, memberName, newValue);
            }
            catch
            {
                if (addedSnapshot)
                {
                    _snapshots.Remove(key);
                }

                throw;
            }
        }
    }

    public bool TryGetOriginalValue<T>(object target, string memberName, out T? value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);

        object? raw;
        bool found;
        lock (_sync)
        {
            found = _snapshots.TryGetValue((target, memberName), out raw);
        }

        if (found)
        {
            if (raw is T typed)
            {
                value = typed;
                return true;
            }

            if (raw is null && default(T) is null)
            {
                value = default;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Returns the snapshotted original value when one exists (including a snapshotted <c>null</c>),
    /// otherwise the member's current value.
    /// </summary>
    public T GetOriginalOrCurrent<T>(object target, string memberName)
    {
        if (TryGetOriginalValue<T>(target, memberName, out var orig))
        {
            return orig!;
        }

        return (T)BridgeReflectionHelpers.GetMemberValue(target, memberName)!;
    }

    public void RegisterPostRestoreAction(string key, Action action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(action);

        lock (_sync)
        {
            _postRestoreActions[key] = action;
        }
    }

    public SnapshotRestoreResult RestoreAll()
    {
        List<KeyValuePair<(object Target, string MemberName), object?>> entries;
        List<KeyValuePair<string, Action>> actions;
        lock (_sync)
        {
            entries = [.. _snapshots];
            actions = [.. _postRestoreActions];
            _postRestoreActions.Clear();
        }

        var restoredFields = 0;
        var failedRestores = new List<string>();
        var restoredKeys = new List<(object Target, string MemberName)>(entries.Count);

        foreach (var ((target, memberName), originalValue) in entries)
        {
            try
            {
                BridgeReflectionHelpers.SetMemberValue(target, memberName, originalValue);
                restoredFields++;
                restoredKeys.Add((target, memberName));
            }
            catch (Exception ex)
            {
                var cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                failedRestores.Add($"{target.GetType().Name}.{memberName}: {cause.Message}");
            }
        }

        lock (_sync)
        {
            foreach (var key in restoredKeys)
            {
                _snapshots.Remove(key);
            }
        }

        foreach (var (key, action) in actions)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failedRestores.Add($"PostRestore[{key}]: {ex.Message}");
            }
        }

        return new SnapshotRestoreResult(restoredFields, failedRestores);
    }

    private sealed class SnapshotKeyComparer : IEqualityComparer<(object Target, string MemberName)>
    {
        public static readonly SnapshotKeyComparer Instance = new();

        public bool Equals((object Target, string MemberName) x, (object Target, string MemberName) y) =>
            ReferenceEquals(x.Target, y.Target) &&
            string.Equals(x.MemberName, y.MemberName, StringComparison.Ordinal);

        public int GetHashCode((object Target, string MemberName) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Target), StringComparer.Ordinal.GetHashCode(obj.MemberName));
    }
}
