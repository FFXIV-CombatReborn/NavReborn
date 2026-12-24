using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Core.Utils;

public struct BitMask(ulong raw = 0)
{
	public ulong Raw = raw;

	public bool this[int index]
	{
		readonly get => (Raw & MaskForBit(index)) != 0;
		set
		{
			if (value)
			{
				Set(index);
			}
			else
			{
				Clear(index);
			}
		}
	}

	public void Reset()
	{
		Raw = 0;
	}

	public readonly bool Any()
	{
		return Raw != 0;
	}

	public readonly bool None()
	{
		return Raw == 0;
	}

	public void Set(int index)
	{
		Raw |= MaskForBit(index);
	}

	public void Clear(int index)
	{
		Raw &= ~MaskForBit(index);
	}

	public void Toggle(int index)
	{
		Raw ^= MaskForBit(index);
	}

	public readonly int NumSetBits()
	{
		return BitOperations.PopCount(Raw);
	}

	public readonly int LowestSetBit()
	{
		return BitOperations.TrailingZeroCount(Raw); // returns out-of-range value (64) if no bits are set
	}

	public readonly int HighestSetBit()
	{
		return 63 - BitOperations.LeadingZeroCount(Raw); // returns out-of-range value (-1) if no bits are set
	}

	public static BitMask operator ~(BitMask a) => new(~a.Raw);
	public static BitMask operator &(BitMask a, BitMask b) => new(a.Raw & b.Raw);
	public static BitMask operator |(BitMask a, BitMask b) => new(a.Raw | b.Raw);
	public static BitMask operator ^(BitMask a, BitMask b) => new(a.Raw ^ b.Raw);
	public static bool operator ==(BitMask a, BitMask b) => a.Raw == b.Raw;
	public static bool operator !=(BitMask a, BitMask b) => a.Raw != b.Raw;

	public readonly IEnumerable<int> SetBits()
	{
		var v = Raw;
		while (v != 0)
		{
			var index = BitOperations.TrailingZeroCount(v);
			yield return index;
			v &= ~(1ul << index);
		}
	}

	private readonly ulong MaskForBit(int index)
	{
		return (uint)index < 64 ? (1ul << index) : 0;
	}

	public override readonly bool Equals(object? obj)
	{
		return obj is BitMask other && this == other;
	}

	public override readonly int GetHashCode()
	{
		return Raw.GetHashCode();
	}

	public override readonly string ToString()
	{
		return $"{Raw:X}";
	}
}
