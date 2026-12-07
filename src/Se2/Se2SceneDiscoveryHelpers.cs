namespace SE2ProtoBridgeCore;

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;

/// <summary>
/// Defensive, inheritance-safe Space Engineers 2 scene, session, entity, and component discovery helpers
/// shared across client-side and server-side SE2 companion plugins. Every method must run on the game thread.
/// </summary>
/// <remarks>
/// Verified against SE2 builds 4.0.0.3169 and 4.1.1.84 (read-only reflection &amp; live in-game): the running
/// <c>VRageCore</c> is a <c>Keen.Game2.GameApp</c> exposing a <b>non-public instance</b> property <c>CoreScene</c>;
/// no static <c>GameCoreScene</c> exists anywhere, so there is deliberately no assembly-scanning fallback.
/// </remarks>
internal static class Se2SceneDiscoveryHelpers
{
    private const BindingFlags DeclaredInstanceFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    private static readonly FieldInfo? EntityComponentsField =
        BridgeReflectionHelpers.FindFieldInHierarchy(typeof(Entity), "Components");

    private static readonly FieldInfo? DEntityPackedField =
        typeof(Entity).GetProperty("DEntity")?.PropertyType.GetField(
            "Packed",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly FieldInfo? PackedUInt32RawField =
        DEntityPackedField?.FieldType.GetField(
            "Packed",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly string[] SessionPropertyNames =
        ["OwnedSession", "Session", "ClientSession", "ServerSession"];

    private static readonly string[] SessionContainerMemberNames =
        ["Components", "SessionComponents", "Entity"];

    private static readonly ConcurrentDictionary<Type, Func<object, GameCoreScene?>> GameCoreSceneExtractors = new();

    private static int _forEachFailureLogged;
    private static int _sceneMissLogged;

    // ------------------------------------------------------------------ scene and sessions

    public static GameCoreScene? TryResolveGameCoreScene()
    {
        try
        {
            var core = Singleton<VRageCore>.Instance;
            if (core is not null)
            {
                if (TryExtractGameCoreScene(core) is { } fromCore)
                {
                    return fromCore;
                }

                var engineObj = core.Engine;
                if (engineObj is not null)
                {
                    if (TryExtractGameCoreScene(engineObj) is { } direct)
                    {
                        return direct;
                    }

                    foreach (var comp in EnumerateEntityComponents(engineObj))
                    {
                        if (TryExtractGameCoreScene(comp) is { } fromComp)
                        {
                            return fromComp;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Resolving GameCoreScene failed.", ex);
        }

        if (Interlocked.Exchange(ref _sceneMissLogged, 1) == 0)
        {
            BridgeDiagnosticsLogger.Info(
                "Se2Scene",
                "GameCoreScene is not available from VRageCore yet (expected before the game app finishes starting). Logged once.");
        }

        return null;
    }

    public static Session? TryGetActiveClientSession(GameCoreScene? coreScene)
    {
        if (coreScene is null)
        {
            return null;
        }

        try
        {
            if (TryExtractSessionFromEntity(coreScene.GameClient) is { IsUnloading: false } clientSession)
            {
                return clientSession;
            }

            foreach (var entity in SafeEnumerateEntities(coreScene.Entities))
            {
                if (ReferenceEquals(entity, coreScene.MainMenu) || ReferenceEquals(entity, coreScene.GameServer))
                {
                    continue;
                }

                if (TryExtractSessionFromEntity(entity) is { IsUnloading: false } session)
                {
                    return session;
                }
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Resolving the active client session failed.", ex);
        }

        return null;
    }

    public static Session? TryGetActiveServerSession(GameCoreScene? coreScene)
    {
        if (coreScene is null)
        {
            return null;
        }

        try
        {
            if (TryExtractSessionFromEntity(coreScene.GameServer) is { IsUnloading: false } serverSession)
            {
                return serverSession;
            }

            foreach (var entity in SafeEnumerateEntities(coreScene.Entities))
            {
                if (ReferenceEquals(entity, coreScene.MainMenu) || ReferenceEquals(entity, coreScene.GameClient))
                {
                    continue;
                }

                if (TryExtractSessionFromEntity(entity) is { IsUnloading: false } session)
                {
                    return session;
                }
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Resolving the active server session failed.", ex);
        }

        return null;
    }

    public static Session? TryExtractSessionFromEntity(Entity? entity)
    {
        if (entity is null)
        {
            return null;
        }

        foreach (var comp in EnumerateEntityComponents(entity))
        {
            if (comp is Session directSession)
            {
                return directSession;
            }

            var ct = comp.GetType();
            foreach (var propName in SessionPropertyNames)
            {
                var prop = BridgeReflectionHelpers.FindPropertyInHierarchy(ct, propName);
                if (prop is not null && prop.GetIndexParameters().Length == 0)
                {
                    try
                    {
                        if (prop.GetValue(comp) is Session session)
                        {
                            return session;
                        }
                    }
                    catch
                    {
                        // A throwing getter on one component must not hide the others.
                    }
                }
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ component lookup

    public static T? TryFindSessionComponent<T>(Session? session) where T : class
    {
        if (session is null)
        {
            return null;
        }

        try
        {
            foreach (var match in EnumerateAllSessionComponents<T>(session))
            {
                return match;
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", $"Searching the session for {typeof(T).Name} failed.", ex);
        }

        return null;
    }

    /// <summary>All distinct (by reference) components of type <typeparamref name="T"/> on the session's entities and component containers.</summary>
    public static List<T> FindAllSessionComponents<T>(Session? session) where T : class
    {
        var results = new List<T>();
        if (session is null)
        {
            return results;
        }

        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var match in EnumerateAllSessionComponents<T>(session))
            {
                if (seen.Add(match))
                {
                    results.Add(match);
                }
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", $"Collecting {typeof(T).Name} components failed.", ex);
        }

        return results;
    }

    private static IEnumerable<T> EnumerateAllSessionComponents<T>(Session session) where T : class
    {
        IEnumerable<Entity> sessionEntities;
        try
        {
            sessionEntities = SafeEnumerateEntities(session.Entities);
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Reading Session.Entities failed.", ex);
            sessionEntities = [];
        }

        foreach (var entity in sessionEntities)
        {
            foreach (var comp in EnumerateEntityComponents(entity))
            {
                if (comp is T match)
                {
                    yield return match;
                }
            }
        }

        var st = session.GetType();
        foreach (var memberName in SessionContainerMemberNames)
        {
            var val = TryReadSessionContainerMember(session, st, memberName);
            if (val is Entity sessionEntity)
            {
                foreach (var comp in EnumerateEntityComponents(sessionEntity))
                {
                    if (comp is T match)
                    {
                        yield return match;
                    }
                }
            }
            else if (val is IEnumerable enumerable)
            {
                foreach (var item in SafeEnumerateObjects(enumerable))
                {
                    if (item is T match)
                    {
                        yield return match;
                    }

                    if (item is Entity itemEntity)
                    {
                        foreach (var comp in EnumerateEntityComponents(itemEntity))
                        {
                            if (comp is T nested)
                            {
                                yield return nested;
                            }
                        }
                    }
                }
            }
        }
    }

    private static object? TryReadSessionContainerMember(Session session, Type sessionType, string memberName)
    {
        try
        {
            var prop = BridgeReflectionHelpers.FindPropertyInHierarchy(sessionType, memberName);
            return prop is not null && prop.GetIndexParameters().Length == 0 ? prop.GetValue(session) : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<object> SafeEnumerateObjects(IEnumerable enumerable)
    {
        var snapshot = new List<object>();
        try
        {
            foreach (var item in enumerable)
            {
                if (item is not null)
                {
                    snapshot.Add(item);
                }
            }
        }
        catch
        {
            // Keep items collected before concurrent modification or getter failure.
        }

        return snapshot;
    }

    public static T? TryFindComponentOnEntity<T>(Entity? entity) where T : class
    {
        if (entity is null)
        {
            return null;
        }

        foreach (var comp in EnumerateEntityComponents(entity))
        {
            if (comp is T match)
            {
                return match;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ enumeration

    /// <summary>
    /// Client, server, main-menu, engine and scene entities followed by the entities of every live session
    /// (de-duplicated by reference).
    /// </summary>
    public static IEnumerable<Entity> EnumerateCandidateCoreAndSessionEntities(GameCoreScene coreScene)
    {
        ArgumentNullException.ThrowIfNull(coreScene);
        return EnumerateCandidateCoreAndSessionEntitiesCore(coreScene);
    }

    private static IEnumerable<Entity> EnumerateCandidateCoreAndSessionEntitiesCore(GameCoreScene coreScene)
    {
        var yielded = new HashSet<Entity>(ReferenceEqualityComparer.Instance);
        var roots = CollectCandidateRoots(coreScene);

        foreach (var entity in roots)
        {
            if (yielded.Add(entity))
            {
                yield return entity;
            }
        }

        foreach (var root in roots)
        {
            Session? session = null;
            try
            {
                var candidate = TryExtractSessionFromEntity(root);
                if (candidate is not null && !candidate.IsUnloading)
                {
                    session = candidate;
                }
            }
            catch (Exception ex)
            {
                BridgeDiagnosticsLogger.Warn("Se2Scene", "Checking session state on candidate root failed.", ex);
            }

            if (session is null)
            {
                continue;
            }

            IEnumerable<Entity> sessionEntities;
            try
            {
                sessionEntities = SafeEnumerateEntities(session.Entities);
            }
            catch (Exception ex)
            {
                BridgeDiagnosticsLogger.Warn("Se2Scene", "Reading Session.Entities failed.", ex);
                continue;
            }

            foreach (var entity in sessionEntities)
            {
                if (yielded.Add(entity))
                {
                    yield return entity;
                }
            }
        }
    }

    private static List<Entity> CollectCandidateRoots(GameCoreScene coreScene)
    {
        var roots = new List<Entity>();
        TryAddRootEntity(roots, () => coreScene.GameClient);
        TryAddRootEntity(roots, () => coreScene.GameServer);
        TryAddRootEntity(roots, () => coreScene.MainMenu);
        TryAddRootEntity(roots, () => coreScene.Engine);

        try
        {
            roots.AddRange(SafeEnumerateEntities(coreScene.Entities));
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Reading GameCoreScene.Entities failed.", ex);
        }

        return roots;
    }

    private static void TryAddRootEntity(List<Entity> roots, Func<Entity?> getter)
    {
        try
        {
            if (getter() is { } entity)
            {
                roots.Add(entity);
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", "Reading GameCoreScene root entity failed.", ex);
        }
    }

    /// <summary>
    /// Snapshot of the <see cref="Entity"/> items in <paramref name="entitiesCollection"/>. If enumeration fails midway
    /// (the collection changed, a getter threw) the entities collected so far are still returned.
    /// </summary>
    public static IEnumerable<Entity> SafeEnumerateEntities(object? entitiesCollection)
    {
        var snapshot = new List<Entity>();
        if (entitiesCollection is not IEnumerable enumerable)
        {
            return snapshot;
        }

        try
        {
            foreach (var item in enumerable)
            {
                if (item is Entity entity)
                {
                    snapshot.Add(entity);
                }
            }
        }
        catch (Exception ex)
        {
            BridgeDiagnosticsLogger.Warn("Se2Scene", $"Entity enumeration stopped early after {snapshot.Count} item(s).", ex);
        }

        return snapshot;
    }

    /// <summary>
    /// Snapshot of an entity's components. Uses Keen's public <c>Entity.ForEach&lt;Component&gt;</c> first and falls back to
    /// reflecting the private <c>Entity.Components</c> field (an <c>ImmutableArray&lt;Component&gt;</c>).
    /// </summary>
    public static IEnumerable<object> EnumerateEntityComponents(Entity? entity)
    {
        var comps = new List<object>();
        if (entity is null)
        {
            return comps;
        }

        try
        {
            entity.ForEach<Component>(
                comp =>
                {
                    if (comp is not null)
                    {
                        comps.Add(comp);
                    }
                },
                false);

            if (comps.Count > 0)
            {
                return comps;
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _forEachFailureLogged, 1) == 0)
            {
                BridgeDiagnosticsLogger.Warn(
                    "Se2Scene",
                    "Entity.ForEach<Component> failed; falling back to reflecting Entity.Components (logged once).",
                    ex);
            }

            comps.Clear();
        }

        try
        {
            object? raw = null;
            if (EntityComponentsField is not null)
            {
                raw = EntityComponentsField.GetValue(entity);
            }
            else if (BridgeReflectionHelpers.FindPropertyInHierarchy(entity.GetType(), "Components") is { } prop &&
                     prop.GetIndexParameters().Length == 0)
            {
                raw = prop.GetValue(entity);
            }

            if (raw is IEnumerable enumerable)
            {
                foreach (var item in enumerable)
                {
                    if (item is not null)
                    {
                        comps.Add(item);
                    }
                }
            }
        }
        catch
        {
            // A default ImmutableArray throws when enumerated; return whatever was collected.
        }

        return comps;
    }

    // ------------------------------------------------------------------ entity helpers shared by both companions

    /// <summary>Walks up to 8 <c>HierarchyComponent</c> parents to find the owning cube grid.</summary>
    public static CubeGridComponent? TryResolveOwningCubeGrid(Entity startEntity)
    {
        ArgumentNullException.ThrowIfNull(startEntity);

        Entity? current = startEntity;
        for (var depth = 0; depth < 8 && current is not null; depth++)
        {
            Entity? parent = null;
            foreach (var comp in EnumerateEntityComponents(current))
            {
                if (comp is CubeGridComponent cg)
                {
                    return cg;
                }

                if (comp is CubeBlockComponent cb && cb.Grid is not null)
                {
                    return cb.Grid;
                }

                if (comp is HierarchyComponent hc)
                {
                    parent = hc.Parent;
                }
            }

            current = parent;
        }

        return null;
    }

    public static bool TryReadWorldTransform(Entity entity, out WorldTransform worldTransform)
    {
        ArgumentNullException.ThrowIfNull(entity);

        worldTransform = WorldTransform.Identity;
        try
        {
            foreach (var comp in EnumerateEntityComponents(entity))
            {
                if (comp is WorldTransformComponent wt)
                {
                    worldTransform = wt.WorldTransform;
                    return true;
                }
            }
        }
        catch
        {
            // Treated as "no transform".
        }

        return false;
    }

    /// <summary>Packed <c>Entity.DEntity</c> id as a decimal string, or a stable hash of <paramref name="fallbackKey"/>.</summary>
    public static string TryReadEntityPackedId(Entity entity, object fallbackKey)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(fallbackKey);

        try
        {
            var dEntity = entity.DEntity;
            if (!dEntity.IsEmpty && DEntityPackedField is not null && PackedUInt32RawField is not null)
            {
                var packedObj = DEntityPackedField.GetValue(dEntity);
                if (packedObj is not null && PackedUInt32RawField.GetValue(packedObj) is ulong raw && raw != 0UL)
                {
                    return raw.ToString(CultureInfo.InvariantCulture);
                }
            }
        }
        catch
        {
            // Fall through to the identity hash.
        }

        return ((uint)RuntimeHelpers.GetHashCode(fallbackKey)).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Display text from a Keen localizable value (<c>RawText</c> when present).</summary>
    public static string ResolveLocalizableDisplayName(object? displayName, string fallback = "Unnamed Grid")
    {
        if (displayName is null)
        {
            return fallback;
        }

        try
        {
            var rawProp = displayName.GetType().GetProperty("RawText", BindingFlags.Public | BindingFlags.Instance);
            if (rawProp?.GetValue(displayName) is string raw && !string.IsNullOrWhiteSpace(raw))
            {
                return raw.Trim();
            }

            var text = displayName.ToString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }
        catch
        {
            // Fall through.
        }

        return fallback;
    }

    /// <summary>Double-precision <c>q * (v, 0) * q^-1</c>, preserving accuracy at planetary world coordinates.</summary>
    public static Vector3D RotateVectorByQuaternion(Vector3D v, Quaternion q)
    {
        double qx = q.X, qy = q.Y, qz = q.Z, qw = q.W;
        var tx = 2.0 * (qy * v.Z - qz * v.Y);
        var ty = 2.0 * (qz * v.X - qx * v.Z);
        var tz = 2.0 * (qx * v.Y - qy * v.X);
        return new Vector3D(
            v.X + qw * tx + (qy * tz - qz * ty),
            v.Y + qw * ty + (qz * tx - qx * tz),
            v.Z + qw * tz + (qx * ty - qy * tx));
    }

    public static double ComputePointToAabbDistance(Vector3D p, Vector3D min, Vector3D max)
    {
        var dx = p.X < min.X ? min.X - p.X : (p.X > max.X ? p.X - max.X : 0.0);
        var dy = p.Y < min.Y ? min.Y - p.Y : (p.Y > max.Y ? p.Y - max.Y : 0.0);
        var dz = p.Z < min.Z ? min.Z - p.Z : (p.Z > max.Z ? p.Z - max.Z : 0.0);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    // ------------------------------------------------------------------ internals

    private static GameCoreScene? TryExtractGameCoreScene(object candidate)
    {
        if (candidate is GameCoreScene gcs)
        {
            return gcs;
        }

        var extractor = GameCoreSceneExtractors.GetOrAdd(candidate.GetType(), BuildGameCoreSceneExtractor);
        return extractor(candidate);
    }

    private static Func<object, GameCoreScene?> BuildGameCoreSceneExtractor(Type candidateType)
    {
        var getters = new List<Func<object, GameCoreScene?>>();
        for (var cur = candidateType; cur is not null; cur = cur.BaseType)
        {
            foreach (var prop in SafeMembers(() => cur.GetProperties(DeclaredInstanceFlags)))
            {
                if (SafeType(() => prop.PropertyType) == typeof(GameCoreScene) && prop.GetIndexParameters().Length == 0)
                {
                    var getter = prop.GetGetMethod(nonPublic: true);
                    if (getter is not null)
                    {
                        getters.Add(obj => getter.Invoke(obj, null) as GameCoreScene);
                    }
                }
            }

            foreach (var field in SafeMembers(() => cur.GetFields(DeclaredInstanceFlags)))
            {
                if (SafeType(() => field.FieldType) == typeof(GameCoreScene))
                {
                    var captured = field;
                    getters.Add(obj => captured.GetValue(obj) as GameCoreScene);
                }
            }
        }

        if (getters.Count == 0)
        {
            return static _ => null;
        }

        var arr = getters.ToArray();
        return obj =>
        {
            foreach (var getter in arr)
            {
                try
                {
                    if (getter(obj) is { } found)
                    {
                        return found;
                    }
                }
                catch
                {
                    // Try the next member.
                }
            }

            return null;
        };
    }

    /// <summary>Some Keen members reference assemblies that cannot be loaded; one bad member must not abort the search.</summary>
    private static T[] SafeMembers<T>(Func<T[]> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return [];
        }
    }

    private static Type? SafeType(Func<Type> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return null;
        }
    }
}
