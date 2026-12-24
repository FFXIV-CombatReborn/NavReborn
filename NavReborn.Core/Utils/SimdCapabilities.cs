using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace NavReborn.Core.Utils;

public static class SimdCapabilities
{
	public static string Describe()
	{
		var sb = new StringBuilder(64);
		if (Vector512.IsHardwareAccelerated)
		{
			sb.Append("512-bit");
		}
		else if (Vector256.IsHardwareAccelerated)
		{
			sb.Append("256-bit");
		}
		else if (Vector128.IsHardwareAccelerated)
		{
			sb.Append("128-bit");
		}
		else
		{
			sb.Append("Scalar");
		}

		var hasTag = false;
		void AppendTag(string tag)
		{
			sb.Append(hasTag ? ", " : " (");
			sb.Append(tag);
			hasTag = true;
		}

		if (Avx512F.IsSupported)
		{
			AppendTag("AVX-512F");
		}

		if (Avx2.IsSupported)
		{
			AppendTag("AVX2");
		}

		if (Fma.IsSupported)
		{
			AppendTag("FMA");
		}

		if (Sse41.IsSupported)
		{
			AppendTag("SSE4.1");
		}
		else if (Sse2.IsSupported)
		{
			AppendTag("SSE2");
		}

		if (AdvSimd.IsSupported)
		{
			AppendTag("AdvSimd");
		}

		if (hasTag)
		{
			sb.Append(')');
		}

		return sb.ToString();
	}
}
