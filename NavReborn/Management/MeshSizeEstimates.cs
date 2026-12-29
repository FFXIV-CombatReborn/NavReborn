using System.Collections.Generic;

namespace NavReborn.Management;

internal static class MeshSizeEstimates
{
	private const long BytesPerKilobyte = 1024;
	private const int DefaultKilobytes = 4800;

	private static readonly Dictionary<uint, int> KilobytesByTerritory = new()
	{
		[129] = 384,
		[134] = 1133,
		[135] = 2048,
		[137] = 2427,
		[138] = 1491,
		[139] = 2192,
		[180] = 3271,
		[250] = 82,
		[132] = 834,
		[148] = 2111,
		[152] = 2295,
		[153] = 1878,
		[154] = 1937,
		[130] = 202,
		[140] = 1965,
		[141] = 1821,
		[145] = 2484,
		[146] = 2596,
		[147] = 1951,
		[144] = 108,
		[155] = 6379,
		[156] = 1826,
		[418] = 210,
		[397] = 7447,
		[401] = 5487,
		[402] = 5878,
		[478] = 249,
		[399] = 7423,
		[398] = 8784,
		[400] = 8786,
		[635] = 367,
		[612] = 7764,
		[620] = 6809,
		[621] = 9375,
		[628] = 373,
		[613] = 5922,
		[614] = 6157,
		[622] = 6558,
		[759] = 319,
		[819] = 530,
		[820] = 293,
		[813] = 6759,
		[814] = 6923,
		[815] = 6638,
		[816] = 5669,
		[817] = 4541,
		[818] = 6220,
		[963] = 475,
		[957] = 3900,
		[958] = 5030,
		[962] = 839,
		[956] = 6756,
		[959] = 5571,
		[960] = 3640,
		[961] = 4808,
		[1185] = 1388,
		[1187] = 7316,
		[1188] = 6483,
		[1189] = 7327,
		[1186] = 735,
		[1190] = 4486,
		[1191] = 9270,
		[1192] = 4226,
	};

	public static long GetBytes(uint territory) => KilobytesByTerritory.GetValueOrDefault(territory, DefaultKilobytes) * BytesPerKilobyte;
}
