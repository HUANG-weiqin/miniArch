namespace MiniArch;

/// <summary>
/// Handles value changes for a component type <typeparamref name="TComponent"/>,
/// projecting to <typeparamref name="TValue"/> for comparison.
/// Used by <see cref="ChangeWatch{TComponent, TValue, THandler}"/>.
/// To watch the whole component, use <typeparamref name="TComponent"/> as
/// <typeparamref name="TValue"/> and return the component from <see cref="Project"/>.
/// </summary>
public interface IChangeHandler<TComponent, TValue>
    where TComponent : unmanaged
    where TValue : unmanaged, IEquatable<TValue>
{
    /// <summary>
    /// Projects a component value into the tracked value.
    /// </summary>
    TValue Project(in TComponent component);

    /// <summary>
    /// Called for each entity whose projected value differs from the snapshot baseline.
    /// </summary>
    void OnChange(World world, Entity entity, in TValue oldValue, in TValue newValue);
}
