using MiniArch.Core;

namespace MiniArchTests.Core;

public sealed class ArrayGrowthTests
{
    [Theory]
    [InlineData(0, 1, 16, 16)]       // empty: the minimum length
    [InlineData(16, 17, 16, 32)]     // one past the end: double
    [InlineData(16, 100, 16, 100)]   // a jump past double: exactly the required length
    [InlineData(0, 1, 0, 1)]         // no minimum
    [InlineData(1 << 30, (1 << 30) + 1, 0, 0x7FFFFFC7)] // doubling is capped at Array.MaxLength
    public void NextLength_doubles_with_a_minimum_and_a_cap(int current, int required, int minLength, int expected)
    {
        Assert.Equal(expected, ArrayGrowth.NextLength(current, required, minLength));
    }

    [Fact]
    public void EnsureLength_keeps_contents_and_leaves_a_long_enough_array_alone()
    {
        var array = new[] { 1, 2, 3 };
        var original = array;

        ArrayGrowth.EnsureLength(ref array, 3, 16);
        Assert.Same(original, array);

        ArrayGrowth.EnsureLength(ref array, 4, 16);
        Assert.Equal(16, array.Length);
        Assert.Equal(new[] { 1, 2, 3 }, array[..3]);
    }
}
