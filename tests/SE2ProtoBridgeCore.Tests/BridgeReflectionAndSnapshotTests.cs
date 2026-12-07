namespace SE2ProtoBridgeCore.Tests;

using System;
using SE2ProtoBridgeCore;

public sealed class BridgeReflectionAndSnapshotTests
{
    private abstract class BaseWeaponDefinition
    {
        private float _internalCooldown = 0.25f;

        public float MaxAngleDeviation { get; private set; } = 0.0232f;

        public int RoundsPerMinute { get; } = 600;

        public float ComputedOnly => _internalCooldown * 2f;

        public float ReadInternalCooldown() => _internalCooldown;
    }

    private sealed class DerivedGunToolDefinition : BaseWeaponDefinition
    {
        public string Label { get; set; } = "Rifle";

        // Deliberately always returns true to prove VanillaDefinitionSnapshotStore uses ReferenceEquals!
        public override bool Equals(object? obj) => obj is DerivedGunToolDefinition;
        public override int GetHashCode() => 42;
    }

    [Fact]
    public void ReflectionHelpers_WalksBaseClassPrivateSetterBackingFieldAndPrivateField()
    {
        var gun = new DerivedGunToolDefinition();

        // Base-class private setter
        Assert.Equal(0.0232f, BridgeReflectionHelpers.GetMemberValue(gun, nameof(BaseWeaponDefinition.MaxAngleDeviation)));
        BridgeReflectionHelpers.SetMemberValue(gun, nameof(BaseWeaponDefinition.MaxAngleDeviation), 0.0025f);
        Assert.Equal(0.0025f, gun.MaxAngleDeviation);

        // Base-class getter-only auto-property (<RoundsPerMinute>k__BackingField)
        Assert.Equal(600, BridgeReflectionHelpers.GetMemberValue(gun, nameof(BaseWeaponDefinition.RoundsPerMinute)));
        BridgeReflectionHelpers.SetMemberValue(gun, nameof(BaseWeaponDefinition.RoundsPerMinute), 120);
        Assert.Equal(120, gun.RoundsPerMinute);

        // Base-class private field
        Assert.Equal(0.25f, BridgeReflectionHelpers.GetMemberValue(gun, "_internalCooldown"));
        BridgeReflectionHelpers.SetMemberValue(gun, "_internalCooldown", 0.5f);
        Assert.Equal(0.5f, gun.ReadInternalCooldown());
    }

    [Fact]
    public void CloneViaMemberwise_ProducesIndependentShallowCopy()
    {
        var original = new DerivedGunToolDefinition { Label = "Original" };
        var clone = BridgeReflectionHelpers.CloneViaMemberwise(original);
        clone.Label = "Cloned";

        Assert.NotSame(original, clone);
        Assert.Equal("Original", original.Label);
        Assert.Equal("Cloned", clone.Label);
    }

    [Fact]
    public void SnapshotStore_SnapshotsOnce_RestoresBaseMembers_AndRunsPostRestoreActions()
    {
        var gun = new DerivedGunToolDefinition();
        var store = new VanillaDefinitionSnapshotStore();
        var postRestoreRan = false;

        store.SnapshotAndSet(gun, nameof(BaseWeaponDefinition.MaxAngleDeviation), 0.004f);
        store.SnapshotAndSet(gun, nameof(BaseWeaponDefinition.MaxAngleDeviation), 0.002f); // second write must keep original 0.0232f
        store.SnapshotAndSet(gun, nameof(BaseWeaponDefinition.RoundsPerMinute), 120);
        store.RegisterPostRestoreAction("reload", () => postRestoreRan = true);

        Assert.Equal(2, store.Count);
        Assert.Equal(0.002f, gun.MaxAngleDeviation);
        Assert.Equal(120, gun.RoundsPerMinute);

        var result = store.RestoreAll();
        Assert.Equal(2, result.RestoredFields);
        Assert.Empty(result.FailedRestores);
        Assert.Equal(0, store.Count);
        Assert.Equal(0.0232f, gun.MaxAngleDeviation);
        Assert.Equal(600, gun.RoundsPerMinute);
        Assert.True(postRestoreRan);
    }

    [Fact]
    public void SnapshotStore_RollsBackSnapshotAtomicallyWhenSetMemberThrows()
    {
        var gun = new DerivedGunToolDefinition();
        var store = new VanillaDefinitionSnapshotStore();

        // ComputedOnly has no setter and no backing field -> SetMemberValue throws MissingMemberException
        Assert.Throws<MissingMemberException>(() =>
            store.SnapshotAndSet(gun, nameof(BaseWeaponDefinition.ComputedOnly), 99f));

        // Atomic rollback: store must NOT retain an un-restorable snapshot entry
        Assert.Equal(0, store.Count);
        var restore = store.RestoreAll();
        Assert.Equal(0, restore.RestoredFields);
        Assert.Empty(restore.FailedRestores);
    }

    [Fact]
    public void SnapshotStore_UsesReferenceIdentityKeysEvenWhenEqualsReturnsTrue()
    {
        var a = new DerivedGunToolDefinition { Label = "A" };
        var b = new DerivedGunToolDefinition { Label = "B" };
        Assert.True(a.Equals(b)); // value-equality lies

        var store = new VanillaDefinitionSnapshotStore();
        store.SnapshotAndSet(a, nameof(DerivedGunToolDefinition.Label), "A2");
        store.SnapshotAndSet(b, nameof(DerivedGunToolDefinition.Label), "B2");

        Assert.Equal(2, store.Count);
        var result = store.RestoreAll();
        Assert.Equal(2, result.RestoredFields);
        Assert.Equal("A", a.Label);
        Assert.Equal("B", b.Label);
    }

    private class IndexedBase
    {
        private string _hidden = "base-hidden";

        public int this[int i] => i;

        public int this[string k] => k.Length;

        public int BaseValue { get; private set; } = 10;

        public string ReadHidden() => _hidden;
    }

    private sealed class IndexedDerived : IndexedBase
    {
        public int this[long index] => (int)index;

        public string DerivedLabel { get; set; } = "derived";
    }

    [Fact]
    public void ReflectionHelpers_DoesNotThrowAmbiguousMatch_OnOverloadedIndexers()
    {
        var obj = new IndexedDerived();

        Assert.Null(BridgeReflectionHelpers.FindPropertyInHierarchy(typeof(IndexedBase), "Item"));
        Assert.Null(BridgeReflectionHelpers.FindPropertyInHierarchy(typeof(IndexedDerived), "Item"));
        Assert.False(BridgeReflectionHelpers.TryGetMemberValue(obj, "Item", out var itemVal));
        Assert.Null(itemVal);
        Assert.Throws<MissingMemberException>(() => BridgeReflectionHelpers.SetMemberValue(obj, "Item", 42));

        Assert.NotNull(BridgeReflectionHelpers.FindPropertyInHierarchy(typeof(IndexedDerived), nameof(IndexedBase.BaseValue)));
        Assert.Equal(10, BridgeReflectionHelpers.GetMemberValue(obj, nameof(IndexedBase.BaseValue)));
        BridgeReflectionHelpers.SetMemberValue(obj, nameof(IndexedBase.BaseValue), 77);
        Assert.Equal(77, obj.BaseValue);

        BridgeReflectionHelpers.SetMemberValue(obj, "_hidden", "updated-hidden");
        Assert.Equal("updated-hidden", obj.ReadHidden());

        // Repeat lookups to exercise cached member accessors.
        Assert.Equal(77, BridgeReflectionHelpers.GetMemberValue(obj, nameof(IndexedBase.BaseValue)));
        Assert.Equal("derived", BridgeReflectionHelpers.GetMemberValue(obj, nameof(IndexedDerived.DerivedLabel)));
        BridgeReflectionHelpers.SetMemberValue(obj, nameof(IndexedDerived.DerivedLabel), "changed");
        Assert.Equal("changed", obj.DerivedLabel);
    }
}
