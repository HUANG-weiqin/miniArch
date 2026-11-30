using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Golden-only component types for V5FormatSentinelTests. Their namespace, names,
// field names and field types are part of the pinned v5 bytes: do not rename,
// move or reuse them elsewhere.
namespace MiniArchTests.Persistence.V5Golden;

[StructLayout(LayoutKind.Sequential)]
internal struct GoldenPadded
{
    public byte Tag;
    public int Value;
}

[StructLayout(LayoutKind.Sequential)]
internal struct GoldenFlags
{
    public bool Enabled;
    public byte Marker;
}

internal enum GoldenMode : short
{
    Halt = -1,
    Idle = 0,
    Run = 1,
}

[InlineArray(3)]
internal struct GoldenInts
{
    public int _element0;
}

internal struct GoldenInline
{
    public GoldenInts Values;
    public ushort Tail;
}

internal unsafe struct GoldenFixed
{
    public int Count;
    public fixed short Values[3];
}

internal struct GoldenScalars
{
    public sbyte S8;
    public ushort U16;
    public char C;
    public uint U32;
    public ulong U64;
    public float F;
    public double D;
    public long I64;
}

internal struct GoldenNested
{
    public GoldenPadded Inner;
    public GoldenMode Mode;
}
