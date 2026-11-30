using MiniArch.Core;

namespace MiniArch;

/// <summary>
/// Component registry compatibility check for cross-process scenarios.
/// </summary>
/// <remarks>
/// <see cref="Core.FrameDelta"/> encodes components by their process-local
/// <c>ComponentType.Value</c>, so peers exchanging deltas must register the
/// same component types in the same order (same binary, deterministic
/// startup). <see cref="Fingerprint"/> lets two processes verify that.
/// <c>WorldSnapshot</c> does not need it: v5 snapshots identify components by
/// assembly-qualified name.
/// </remarks>
public static class ComponentSchema
{
    /// <summary>
    /// Computes a SHA-256 fingerprint of the global component registry,
    /// capturing the current id→type assignment at call time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fingerprint is <b>order-dependent</b>: it captures not just which
    /// types are registered but in which order, because
    /// <see cref="Core.FrameDelta"/> encodes component ids as process-local
    /// integers.
    /// </para>
    /// <para>
    /// Call this only when you need to verify registry compatibility between
    /// two processes (e.g., during development when investigating a divergence,
    /// or as a build-version sanity check). It reflects whatever has been
    /// registered so far —types registered lazily after the call won't be
    /// included.
    /// </para>
    /// <code>
    /// var mine = ComponentSchema.Fingerprint();
    /// // compare with another process's fingerprint
    /// if (!mine.AsSpan().SequenceEqual(theirs))
    ///     Console.WriteLine("Registry mismatch —different builds?");
    /// </code>
    /// </remarks>
    /// <returns>32-byte SHA-256 fingerprint.</returns>
    public static byte[] Fingerprint() => ComponentRegistry.Shared.GetFingerprint();
}
