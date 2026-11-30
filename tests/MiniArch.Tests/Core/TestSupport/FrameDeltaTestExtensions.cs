using MiniArch.Core;

namespace MiniArch.Tests.Core.TestSupport;

internal static class FrameDeltaTestExtensions
{
    /// <summary>
    /// Every operation in wire order as (kind, endpoint entity). Payloads are
    /// skipped, not decoded. Decodes afresh on every call (no cache), so it
    /// reflects a reused delta's current content.
    /// </summary>
    public static List<(DeltaOpKind Kind, Entity Entity)> Ops(this FrameDelta delta)
    {
        var ops = new List<(DeltaOpKind Kind, Entity Entity)>();
        var decoder = delta.GetDecoder();
        while (decoder.MoveNext())
        {
            ops.Add((decoder.Kind, decoder.Entity));
            switch (decoder.Kind)
            {
                case DeltaOpKind.Add:
                case DeltaOpKind.Set:
                    decoder.SkipData();
                    break;
                case DeltaOpKind.Remove:
                    decoder.ReadComponentType();
                    break;
                case DeltaOpKind.Create:
                    decoder.SkipCreatePayload();
                    break;
                case DeltaOpKind.Reserve:
                case DeltaOpKind.Release:
                case DeltaOpKind.Destroy:
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled DeltaOpKind {decoder.Kind}.");
            }
        }

        return ops;
    }

    /// <summary>
    /// Whether <paramref name="entity"/> appears as an operation endpoint.
    /// Component payload Entity fields are not scanned.
    /// </summary>
    public static bool HasEntity(this FrameDelta delta, Entity entity) =>
        delta.Ops().Exists(op => op.Entity.Equals(entity));
}

/// <summary>Test-only shorthands for building a <see cref="FrameDelta"/>.</summary>
internal static class TestDelta
{
    /// <summary>Allocates a delta and deserializes <paramref name="wire"/> into it.</summary>
    public static FrameDelta FromWire(ReadOnlySpan<byte> wire)
    {
        var delta = new FrameDelta();
        delta.Deserialize(wire);
        return delta;
    }
}
