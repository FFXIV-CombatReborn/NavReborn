#nullable disable
/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
DotRecast Copyright (c) 2023 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using DotRecast.Core;
using System;
using System.Collections.Generic;

namespace DotRecast.Recast
{
	using static RcCommons;
	using static RcConstants;

	public static class RcRegions
	{
		const int RC_NULL_NEI = 0xffff;

		private const int LevelsPerPhase = 8;

		private static unsafe int CalculateDistanceField(RcCompactHeightfield chf, ushort* src)
		{
			var spanCount = chf.spanCount;
			fixed (int* links = chf.links)
			fixed (int* areas = chf.areas)
			{
				// Mark boundary cells.
				for (var i = 0; i < spanCount; ++i)
				{
					var link = links + i * 4;
					var area = areas[i];
					var isInner = link[0] >= 0 && areas[link[0]] == area
						&& link[1] >= 0 && areas[link[1]] == area
						&& link[2] >= 0 && areas[link[2]] == area
						&& link[3] >= 0 && areas[link[3]] == area;
					src[i] = isInner ? ushort.MaxValue : (ushort)0;
				}

				// Pass 1
				for (var i = 0; i < spanCount; ++i)
				{
					var distance = (int)src[i];
					if (distance != 0)
					{
						distance = NearerDistance(links, src, i, 0, 3, distance);
						src[i] = (ushort)NearerDistance(links, src, i, 3, 2, distance);
					}
				}

				// Pass 2
				var maxDist = 0;
				for (var i = spanCount - 1; i >= 0; --i)
				{
					var distance = (int)src[i];
					if (distance != 0)
					{
						distance = NearerDistance(links, src, i, 2, 1, distance);
						distance = NearerDistance(links, src, i, 1, 0, distance);
						src[i] = (ushort)distance;
						maxDist = Math.Max(maxDist, distance);
					}
				}
				return maxDist;
			}
		}

		private static unsafe int NearerDistance(int* links, ushort* src, int span, int side, int diagonal, int distance)
		{
			var neighbour = links[span * 4 + side];
			if (neighbour < 0)
			{
				return distance;
			}

			distance = Math.Min(distance, src[neighbour] + 2);
			neighbour = links[neighbour * 4 + diagonal];
			return neighbour < 0 ? distance : Math.Min(distance, src[neighbour] + 3);
		}

		private static unsafe void BoxBlur(RcCompactHeightfield chf, int thr, ushort* src, ushort* dst)
		{
			thr *= 2;
			fixed (int* links = chf.links)
			{
				for (var i = 0; i < chf.spanCount; ++i)
				{
					var cd = (int)src[i];
					if (cd <= thr)
					{
						dst[i] = (ushort)cd;
						continue;
					}

					var d = cd;
					for (var dir = 0; dir < 4; ++dir)
					{
						var ai = links[i * 4 + dir];
						if (ai < 0)
						{
							d += cd * 2;
							continue;
						}

						var ai2 = links[ai * 4 + ((dir + 1) & 0x3)];
						d += src[ai] + (ai2 >= 0 ? src[ai2] : cd);
					}

					dst[i] = (ushort)((d + 5) / 9);
				}
			}
		}

		private readonly unsafe ref struct Watershed(int* links, int* areas, ushort* dist, int* srcReg, int* srcDist, int* stack, int* frontier)
		{
			private const int Queued = int.MinValue;

			public bool Flood(int seed, int level, int r)
			{
				var area = areas[seed];

				// Flood fill mark region.
				stack[0] = seed;
				srcReg[seed] = r;
				srcDist[seed] = 0;

				var lev = level >= 2 ? level - 2 : 0;
				var flooded = false;
				var stackSize = 1;
				while (stackSize > 0)
				{
					var ci = stack[--stackSize];
					if (TouchesOtherRegion(ci, r, area))
					{
						srcReg[ci] = 0;
						continue;
					}

					flooded = true;

					// Expand neighbours.
					for (var dir = 0; dir < 4; ++dir)
					{
						var ai = links[ci * 4 + dir];
						if (ai >= 0 && areas[ai] == area && dist[ai] >= lev && srcReg[ai] == 0)
						{
							srcReg[ai] = r;
							srcDist[ai] = 0;
							stack[stackSize++] = ai;
						}
					}
				}
				return flooded;
			}

			// Check if any of the neighbours already have a valid region set.
			private bool TouchesOtherRegion(int ci, int r, int area)
			{
				for (var dir = 0; dir < 4; ++dir)
				{
					// 8 connected
					var ai = links[ci * 4 + dir];
					if (ai < 0 || areas[ai] != area)
					{
						continue;
					}

					var nr = srcReg[ai];
					if ((nr & RC_BORDER_REG) != 0)
					{
						continue;
					}

					if (nr != 0 && nr != r)
					{
						return true;
					}

					var ai2 = links[ai * 4 + ((dir + 1) & 0x3)];
					if (ai2 >= 0 && areas[ai2] == area && srcReg[ai2] != 0 && srcReg[ai2] != r)
					{
						return true;
					}
				}
				return false;
			}

			public void Expand(int maxIter, int level, ReadOnlySpan<int> cells)
			{
				var queued = 0;
				foreach (var cell in cells)
				{
					if (srcReg[cell] == 0)
					{
						frontier[queued++] = cell;
					}
				}

				for (var iter = 1; queued > 0; ++iter)
				{
					var changed = 0;
					for (var j = 0; j < queued; ++j)
					{
						var i = frontier[j];
						var r = NearestRegion(i, out var distance);
						srcReg[i] = -r;
						if (r != 0)
						{
							srcDist[i] = distance;
							stack[changed++] = i;
						}
					}

					queued = 0;
					var isLast = level > 0 && iter >= maxIter;
					for (var j = 0; j < changed; ++j)
					{
						var i = stack[j];
						srcReg[i] = -srcReg[i];
						for (var dir = 0; dir < 4 && !isLast; ++dir)
						{
							var ai = links[i * 4 + dir];
							if (ai >= 0 && srcReg[ai] == 0 && areas[ai] == areas[i] && dist[ai] >= level)
							{
								srcReg[ai] = Queued;
								frontier[queued++] = ai;
							}
						}
					}
				}
			}

			private int NearestRegion(int i, out int distance)
			{
				var r = 0;
				distance = 0xffff;
				for (var dir = 0; dir < 4; ++dir)
				{
					var ai = links[i * 4 + dir];
					if (ai < 0 || areas[ai] != areas[i])
					{
						continue;
					}

					var nr = srcReg[ai];
					if (nr > 0 && (nr & RC_BORDER_REG) == 0 && srcDist[ai] + 2 < distance)
					{
						r = nr;
						distance = srcDist[ai] + 2;
					}
				}
				return r;
			}
		}

		private static void RemoveAdjacentNeighbours(RcRegion reg)
		{
			// Remove adjacent duplicates.
			for (var i = 0; i < reg.connections.Count && reg.connections.Count > 1;)
			{
				var ni = (i + 1) % reg.connections.Count;
				if (reg.connections[i] == reg.connections[ni])
				{
					reg.connections.RemoveAt(i);
				}
				else
				{
					++i;
				}
			}
		}

		private static void ReplaceNeighbour(RcRegion reg, int oldId, int newId)
		{
			var neiChanged = false;
			for (var i = 0; i < reg.connections.Count; ++i)
			{
				if (reg.connections[i] == oldId)
				{
					reg.connections[i] = newId;
					neiChanged = true;
				}
			}

			for (var i = 0; i < reg.floors.Count; ++i)
			{
				if (reg.floors[i] == oldId)
				{
					reg.floors[i] = newId;
				}
			}

			if (neiChanged)
			{
				RemoveAdjacentNeighbours(reg);
			}
		}

		private static bool CanMergeWithRegion(RcRegion rega, RcRegion regb)
		{
			if (rega.areaType != regb.areaType)
			{
				return false;
			}

			var n = 0;
			for (var i = 0; i < rega.connections.Count; ++i)
			{
				if (rega.connections[i] == regb.id)
				{
					n++;
				}
			}

			if (n > 1)
			{
				return false;
			}

			for (var i = 0; i < rega.floors.Count; ++i)
			{
				if (rega.floors[i] == regb.id)
				{
					return false;
				}
			}

			return true;
		}

		private static void AddUniqueFloorRegion(RcRegion reg, int n)
		{
			if (!reg.floors.Contains(n))
			{
				reg.floors.Add(n);
			}
		}

		private static bool MergeRegions(RcRegion rega, RcRegion regb)
		{
			var aid = rega.id;
			var bid = regb.id;

			// Duplicate current neighbourhood.
			var acon = new List<int>(rega.connections);
			var bcon = regb.connections;

			// Find insertion point on A.
			var insa = -1;
			for (var i = 0; i < acon.Count; ++i)
			{
				if (acon[i] == bid)
				{
					insa = i;
					break;
				}
			}

			if (insa == -1)
			{
				return false;
			}

			// Find insertion point on B.
			var insb = -1;
			for (var i = 0; i < bcon.Count; ++i)
			{
				if (bcon[i] == aid)
				{
					insb = i;
					break;
				}
			}

			if (insb == -1)
			{
				return false;
			}

			// Merge neighbours.
			rega.connections.Clear();
			for (int i = 0, ni = acon.Count; i < ni - 1; ++i)
			{
				rega.connections.Add(acon[(insa + 1 + i) % ni]);
			}

			for (int i = 0, ni = bcon.Count; i < ni - 1; ++i)
			{
				rega.connections.Add(bcon[(insb + 1 + i) % ni]);
			}

			RemoveAdjacentNeighbours(rega);

			for (var j = 0; j < regb.floors.Count; ++j)
			{
				AddUniqueFloorRegion(rega, regb.floors[j]);
			}

			rega.spanCount += regb.spanCount;
			regb.spanCount = 0;
			regb.connections.Clear();

			return true;
		}

		private static bool IsRegionConnectedToBorder(RcRegion reg)
		{
			// Region is connected to border if
			// one of the neighbours is null id.
			return reg.connections.Contains(0);
		}

		private static int NeighbourRegion(RcCompactHeightfield chf, int[] srcReg, int i, int dir)
		{
			var ai = chf.links[i * 4 + dir];
			return ai >= 0 ? srcReg[ai] : 0;
		}

		private static bool IsSolidEdge(RcCompactHeightfield chf, int[] srcReg, int i, int dir)
		{
			return NeighbourRegion(chf, srcReg, i, dir) != srcReg[i];
		}

		private static void WalkContour(int i, int dir, RcCompactHeightfield chf, int[] srcReg,
			List<int> cont)
		{
			var startDir = dir;
			var starti = i;

			var curReg = NeighbourRegion(chf, srcReg, i, dir);
			cont.Add(curReg);

			var iter = 0;
			while (++iter < 40000)
			{
				var r = NeighbourRegion(chf, srcReg, i, dir);
				if (r != srcReg[i])
				{
					// Choose the edge corner
					if (r != curReg)
					{
						curReg = r;
						cont.Add(curReg);
					}

					dir = (dir + 1) & 0x3; // Rotate CW
				}
				else
				{
					var ni = chf.links[i * 4 + dir];
					if (ni == -1)
					{
						// Should not happen.
						return;
					}

					i = ni;
					dir = (dir + 3) & 0x3; // Rotate CCW
				}

				if (starti == i && startDir == dir)
				{
					break;
				}
			}

			// Remove adjacent duplicates.
			if (cont.Count > 1)
			{
				for (var j = 0; j < cont.Count;)
				{
					var nj = (j + 1) % cont.Count;
					if (cont[j] == cont[nj])
					{
						cont.RemoveAt(j);
					}
					else
					{
						++j;
					}
				}
			}
		}

		private static int MergeAndFilterRegions(RcContext ctx, int minRegionArea, int mergeRegionSize, int maxRegionId,
			RcCompactHeightfield chf, int[] srcReg, List<int> overlaps)
		{
			var w = chf.width;
			var h = chf.height;

			var nreg = maxRegionId + 1;
			var regions = new RcRegion[nreg];

			// Construct regions
			for (var i = 0; i < nreg; ++i)
			{
				regions[i] = new RcRegion(i);
			}

			// Find edge of a region and find connections around the contour.
			for (var y = 0; y < h; ++y)
			{
				for (var x = 0; x < w; ++x)
				{
					ref var c = ref chf.cells[x + y * w];
					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						var r = srcReg[i];
						if (r == 0 || r >= nreg)
						{
							continue;
						}

						var reg = regions[r];
						reg.spanCount++;

						// Update floors.
						for (var j = c.index; j < ni; ++j)
						{
							if (i == j)
							{
								continue;
							}

							var floorId = srcReg[j];
							if (floorId == 0 || floorId >= nreg)
							{
								continue;
							}

							if (floorId == r)
							{
								reg.overlap = true;
							}

							AddUniqueFloorRegion(reg, floorId);
						}

						// Have found contour
						if (reg.connections.Count > 0)
						{
							continue;
						}

						reg.areaType = chf.areas[i];

						// Check if this cell is next to a border.
						var ndir = -1;
						for (var dir = 0; dir < 4; ++dir)
						{
							if (IsSolidEdge(chf, srcReg, i, dir))
							{
								ndir = dir;
								break;
							}
						}

						if (ndir != -1)
						{
							// The cell is at border.
							// Walk around the contour to find all the neighbours.
							WalkContour(i, ndir, chf, srcReg, reg.connections);
						}
					}
				}
			}

			// Remove too small regions.
			var stack = new List<int>(32);
			var trace = new List<int>(32);
			for (var i = 0; i < nreg; ++i)
			{
				var reg = regions[i];
				if (reg.id == 0 || (reg.id & RC_BORDER_REG) != 0)
				{
					continue;
				}

				if (reg.spanCount == 0)
				{
					continue;
				}

				if (reg.visited)
				{
					continue;
				}

				// Count the total size of all the connected regions.
				// Also keep track of the regions connects to a tile border.
				var connectsToBorder = false;
				var spanCount = 0;
				stack.Clear();
				trace.Clear();

				reg.visited = true;
				stack.Add(i);

				while (stack.Count > 0)
				{
					// Pop
					var ri = stack[^1];
					stack.RemoveAt(stack.Count - 1);

					var creg = regions[ri];

					spanCount += creg.spanCount;
					trace.Add(ri);

					for (var j = 0; j < creg.connections.Count; ++j)
					{
						if ((creg.connections[j] & RC_BORDER_REG) != 0)
						{
							connectsToBorder = true;
							continue;
						}

						var neireg = regions[creg.connections[j]];
						if (neireg.visited)
						{
							continue;
						}

						if (neireg.id == 0 || (neireg.id & RC_BORDER_REG) != 0)
						{
							continue;
						}

						// Visit
						stack.Add(neireg.id);
						neireg.visited = true;
					}
				}

				// If the accumulated regions size is too small, remove it.
				// Do not remove areas which connect to tile borders
				// as their size cannot be estimated correctly and removing them
				// can potentially remove necessary areas.
				if (spanCount < minRegionArea && !connectsToBorder)
				{
					// Kill all visited regions.
					for (var j = 0; j < trace.Count; ++j)
					{
						regions[trace[j]].spanCount = 0;
						regions[trace[j]].id = 0;
					}
				}
			}

			// Merge too small regions to neighbour regions.
			var mergeCount = 0;
			do
			{
				mergeCount = 0;
				for (var i = 0; i < nreg; ++i)
				{
					var reg = regions[i];
					if (reg.id == 0 || (reg.id & RC_BORDER_REG) != 0)
					{
						continue;
					}

					if (reg.overlap)
					{
						continue;
					}

					if (reg.spanCount == 0)
					{
						continue;
					}

					// Check to see if the region should be merged.
					if (reg.spanCount > mergeRegionSize && IsRegionConnectedToBorder(reg))
					{
						continue;
					}

					// Small region with more than 1 connection.
					// Or region which is not connected to a border at all.
					// Find smallest neighbour region that connects to this one.
					var smallest = 0xfffffff;
					var mergeId = reg.id;
					for (var j = 0; j < reg.connections.Count; ++j)
					{
						if ((reg.connections[j] & RC_BORDER_REG) != 0)
						{
							continue;
						}

						var mreg = regions[reg.connections[j]];
						if (mreg.id == 0 || (mreg.id & RC_BORDER_REG) != 0 || mreg.overlap)
						{
							continue;
						}

						if (mreg.spanCount < smallest && CanMergeWithRegion(reg, mreg) && CanMergeWithRegion(mreg, reg))
						{
							smallest = mreg.spanCount;
							mergeId = mreg.id;
						}
					}

					// Found new id.
					if (mergeId != reg.id)
					{
						var oldId = reg.id;
						var target = regions[mergeId];

						// Merge neighbours.
						if (MergeRegions(target, reg))
						{
							// Fixup regions pointing to current region.
							for (var j = 0; j < nreg; ++j)
							{
								if (regions[j].id == 0 || (regions[j].id & RC_BORDER_REG) != 0)
								{
									continue;
								}

								// If another region was already merged into current region
								// change the nid of the previous region too.
								if (regions[j].id == oldId)
								{
									regions[j].id = mergeId;
								}

								// Replace the current region with the new one if the
								// current regions is neighbour.
								ReplaceNeighbour(regions[j], oldId, mergeId);
							}

							mergeCount++;
						}
					}
				}
			} while (mergeCount > 0);

			// Compress region Ids.
			for (var i = 0; i < nreg; ++i)
			{
				regions[i].remap = false;
				if (regions[i].id == 0)
				{
					continue; // Skip nil regions.
				}

				if ((regions[i].id & RC_BORDER_REG) != 0)
				{
					continue; // Skip external regions.
				}

				regions[i].remap = true;
			}

			var regIdGen = 0;
			for (var i = 0; i < nreg; ++i)
			{
				if (!regions[i].remap)
				{
					continue;
				}

				var oldId = regions[i].id;
				var newId = ++regIdGen;
				for (var j = i; j < nreg; ++j)
				{
					if (regions[j].id == oldId)
					{
						regions[j].id = newId;
						regions[j].remap = false;
					}
				}
			}

			maxRegionId = regIdGen;

			// Remap regions.
			for (var i = 0; i < chf.spanCount; ++i)
			{
				if ((srcReg[i] & RC_BORDER_REG) == 0)
				{
					srcReg[i] = regions[srcReg[i]].id;
				}
			}

			// Return regions that we found to be overlapping.
			for (var i = 0; i < nreg; ++i)
			{
				if (regions[i].overlap)
				{
					overlaps.Add(regions[i].id);
				}
			}

			return maxRegionId;
		}

		private static void AddUniqueConnection(RcRegion reg, int n)
		{
			if (!reg.connections.Contains(n))
			{
				reg.connections.Add(n);
			}
		}

		private static bool MergeAndFilterLayerRegions(RcContext ctx, int minRegionArea, ref int maxRegionId, RcCompactHeightfield chf, int[] srcReg)
		{
			var w = chf.width;
			var h = chf.height;

			var nreg = maxRegionId + 1;
			var regions = new RcRegion[nreg];

			// Construct regions
			for (var i = 0; i < nreg; ++i)
			{
				regions[i] = new RcRegion(i);
			}

			// Find region neighbours and overlapping regions.
			var lregs = new List<int>(32);
			for (var y = 0; y < h; ++y)
			{
				for (var x = 0; x < w; ++x)
				{
					ref var c = ref chf.cells[x + y * w];

					lregs.Clear();

					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						ref var s = ref chf.spans[i];
						var area = chf.areas[i];
						var ri = srcReg[i];
						if (ri == 0 || ri >= nreg)
						{
							continue;
						}

						var reg = regions[ri];

						reg.spanCount++;
						reg.areaType = area;

						reg.ymin = Math.Min(reg.ymin, s.y);
						reg.ymax = Math.Max(reg.ymax, s.y);

						// Collect all region layers.
						lregs.Add(ri);

						// Update neighbours
						for (var dir = 0; dir < 4; ++dir)
						{
							var ai = chf.links[i * 4 + dir];
							if (ai >= 0)
							{
								var rai = srcReg[ai];
								if (rai > 0 && rai < nreg && rai != ri)
								{
									AddUniqueConnection(reg, rai);
								}

								if ((rai & RC_BORDER_REG) != 0)
								{
									reg.connectsToBorder = true;
								}
							}
						}
					}

					// Update overlapping regions.
					for (var i = 0; i < lregs.Count - 1; ++i)
					{
						for (var j = i + 1; j < lregs.Count; ++j)
						{
							if (lregs[i] != lregs[j])
							{
								var ri = regions[lregs[i]];
								var rj = regions[lregs[j]];
								AddUniqueFloorRegion(ri, lregs[j]);
								AddUniqueFloorRegion(rj, lregs[i]);
							}
						}
					}
				}
			}

			// Create 2D layers from regions.
			var layerId = 1;

			for (var i = 0; i < nreg; ++i)
			{
				regions[i].id = 0;
			}

			// Merge montone regions to create non-overlapping areas.
			var stack = new List<int>(32);
			for (var i = 1; i < nreg; ++i)
			{
				var root = regions[i];
				// Skip already visited.
				if (root.id != 0)
				{
					continue;
				}

				// Start search.
				root.id = layerId;

				stack.Clear();
				stack.Add(i);

				while (stack.Count > 0)
				{
					// Pop front
					var idx = stack[0];
					stack.RemoveAt(0);
					var reg = regions[idx];

					var ncons = reg.connections.Count;
					for (var j = 0; j < ncons; ++j)
					{
						var nei = reg.connections[j];
						var regn = regions[nei];
						// Skip already visited.
						if (regn.id != 0)
						{
							continue;
						}

						// Skip if different area type, do not connect regions with different area type.
						if (reg.areaType != regn.areaType)
						{
							continue;
						}

						// Skip if the neighbour is overlapping root region.
						var overlap = false;
						for (var k = 0; k < root.floors.Count; k++)
						{
							if (root.floors[k] == nei)
							{
								overlap = true;
								break;
							}
						}

						if (overlap)
						{
							continue;
						}

						// Deepen
						stack.Add(nei);

						// Mark layer id
						regn.id = layerId;
						// Merge current layers to root.
						for (var k = 0; k < regn.floors.Count; ++k)
						{
							AddUniqueFloorRegion(root, regn.floors[k]);
						}

						root.ymin = Math.Min(root.ymin, regn.ymin);
						root.ymax = Math.Max(root.ymax, regn.ymax);
						root.spanCount += regn.spanCount;
						regn.spanCount = 0;
						root.connectsToBorder = root.connectsToBorder || regn.connectsToBorder;
					}
				}

				layerId++;
			}

			// Remove small regions
			for (var i = 0; i < nreg; ++i)
			{
				if (regions[i].spanCount > 0 && regions[i].spanCount < minRegionArea && !regions[i].connectsToBorder)
				{
					var reg = regions[i].id;
					for (var j = 0; j < nreg; ++j)
					{
						if (regions[j].id == reg)
						{
							regions[j].id = 0;
						}
					}
				}
			}

			// Compress region Ids.
			for (var i = 0; i < nreg; ++i)
			{
				regions[i].remap = false;
				if (regions[i].id == 0)
				{
					continue; // Skip nil regions.
				}

				if ((regions[i].id & RC_BORDER_REG) != 0)
				{
					continue; // Skip external regions.
				}

				regions[i].remap = true;
			}

			var regIdGen = 0;
			for (var i = 0; i < nreg; ++i)
			{
				if (!regions[i].remap)
				{
					continue;
				}

				var oldId = regions[i].id;
				var newId = ++regIdGen;
				for (var j = i; j < nreg; ++j)
				{
					if (regions[j].id == oldId)
					{
						regions[j].id = newId;
						regions[j].remap = false;
					}
				}
			}

			maxRegionId = regIdGen;

			// Remap regions.
			for (var i = 0; i < chf.spanCount; ++i)
			{
				if ((srcReg[i] & RC_BORDER_REG) == 0)
				{
					srcReg[i] = regions[srcReg[i]].id;
				}
			}

			return true;
		}

		/// @par
		///
		/// This is usually the second to the last step in creating a fully built
		/// compact heightfield. This step is required before regions are built
		/// using #rcBuildRegions or #rcBuildRegionsMonotone.
		///
		/// After this step, the distance data is available via the rcCompactHeightfield::maxDistance
		/// and rcCompactHeightfield::dist fields.
		///
		/// @see rcCompactHeightfield, rcBuildRegions, rcBuildRegionsMonotone
		public static unsafe void BuildDistanceField(RcContext ctx, RcCompactHeightfield chf)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_DISTANCEFIELD);

			chf.dist = RcBuildScratch.Rent(ref chf.scratch.blurredDistances, chf.spanCount);
			fixed (ushort* src = RcBuildScratch.Rent(ref chf.scratch.distances, chf.spanCount))
			fixed (ushort* dst = chf.dist)
			{
				ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_DISTANCEFIELD_DIST);
				chf.maxDistance = CalculateDistanceField(chf, src);
				ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_DISTANCEFIELD_DIST);

				ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_DISTANCEFIELD_BLUR);
				BoxBlur(chf, 1, src, dst);
				ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_DISTANCEFIELD_BLUR);
			}
		}

		private static void PaintRectRegion(int minx, int maxx, int miny, int maxy, int regId, RcCompactHeightfield chf,
			int[] srcReg)
		{
			var w = chf.width;
			for (var y = miny; y < maxy; ++y)
			{
				for (var x = minx; x < maxx; ++x)
				{
					ref var c = ref chf.cells[x + y * w];
					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						if (chf.areas[i] != RC_NULL_AREA)
						{
							srcReg[i] = regId;
						}
					}
				}
			}
		}

		/// @par
		///
		/// Non-null regions will consist of connected, non-overlapping walkable spans that form a single contour.
		/// Contours will form simple polygons.
		///
		/// If multiple regions form an area that is smaller than @p minRegionArea, then all spans will be
		/// re-assigned to the zero (null) region.
		///
		/// Partitioning can result in smaller than necessary regions. @p mergeRegionArea helps
		/// reduce unnecessarily small regions.
		///
		/// See the #rcConfig documentation for more information on the configuration parameters.
		///
		/// The region data will be available via the rcCompactHeightfield::maxRegions
		/// and rcCompactSpan::reg fields.
		///
		/// @warning The distance field must be created using #rcBuildDistanceField before attempting to build regions.
		///
		/// @see rcCompactHeightfield, rcCompactSpan, rcBuildDistanceField, rcBuildRegionsMonotone, rcConfig
		public static void BuildRegionsMonotone(RcContext ctx, RcCompactHeightfield chf, int minRegionArea,
			int mergeRegionArea)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS);

			var w = chf.width;
			var h = chf.height;
			var borderSize = chf.borderSize;
			var id = 1;

			var srcReg = RentRegions(chf);

			var nsweeps = Math.Max(chf.width, chf.height);
			var sweeps = new RcSweepSpan[nsweeps];
			for (var i = 0; i < sweeps.Length; i++)
			{
				sweeps[i] = new RcSweepSpan();
			}

			// Mark border regions.
			PaintBorderRegions(chf, srcReg, ref id);

			var prev = new int[1024];

			// Sweep one line at a time.
			for (var y = borderSize; y < h - borderSize; ++y)
			{
				// Collect spans from this row.
				if (prev.Length < id * 2)
				{
					prev = new int[id * 2];
				}
				else
				{
					Array.Fill(prev, 0, 0, (id) - (0));
				}

				var rid = 1;

				for (var x = borderSize; x < w - borderSize; ++x)
				{
					ref var c = ref chf.cells[x + y * w];

					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						if (chf.areas[i] == RC_NULL_AREA)
						{
							continue;
						}

						// -x
						var previd = 0;
						var left = chf.links[i * 4 + 0];
						if (left >= 0)
						{
							if ((srcReg[left] & RC_BORDER_REG) == 0 && chf.areas[i] == chf.areas[left])
							{
								previd = srcReg[left];
							}
						}

						if (previd == 0)
						{
							previd = rid++;
							sweeps[previd].rid = previd;
							sweeps[previd].ns = 0;
							sweeps[previd].nei = 0;
						}

						// -y
						var below = chf.links[i * 4 + 3];
						if (below >= 0)
						{
							if (srcReg[below] != 0 && (srcReg[below] & RC_BORDER_REG) == 0 && chf.areas[i] == chf.areas[below])
							{
								var nr = srcReg[below];
								if (sweeps[previd].nei == 0 || sweeps[previd].nei == nr)
								{
									sweeps[previd].nei = nr;
									sweeps[previd].ns++;
									if (prev.Length <= nr)
									{
										Array.Resize(ref prev, prev.Length * 2);
									}

									prev[nr]++;
								}
								else
								{
									sweeps[previd].nei = RC_NULL_NEI;
								}
							}
						}

						srcReg[i] = previd;
					}
				}

				// Create unique ID.
				for (var i = 1; i < rid; ++i)
				{
					if (sweeps[i].nei != RC_NULL_NEI && sweeps[i].nei != 0 && prev[sweeps[i].nei] == sweeps[i].ns)
					{
						sweeps[i].id = sweeps[i].nei;
					}
					else
					{
						sweeps[i].id = id++;
					}
				}

				// Remap IDs
				for (var x = borderSize; x < w - borderSize; ++x)
				{
					ref var c = ref chf.cells[x + y * w];

					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						if (srcReg[i] > 0 && srcReg[i] < rid)
						{
							srcReg[i] = sweeps[srcReg[i]].id;
						}
					}
				}
			}

			ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FILTER);
			// Merge regions and filter out small regions.
			List<int> overlaps = [];
			chf.maxRegions = MergeAndFilterRegions(ctx, minRegionArea, mergeRegionArea, id, chf, srcReg, overlaps);

			// Monotone partitioning does not generate overlapping regions.
			ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FILTER);
		}

		/// @par
		///
		/// Non-null regions will consist of connected, non-overlapping walkable spans that form a single contour.
		/// Contours will form simple polygons.
		///
		/// If multiple regions form an area that is smaller than @p minRegionArea, then all spans will be
		/// re-assigned to the zero (null) region.
		///
		/// Watershed partitioning can result in smaller than necessary regions, especially in diagonal corridors.
		/// @p mergeRegionArea helps reduce unnecessarily small regions.
		///
		/// See the #rcConfig documentation for more information on the configuration parameters.
		///
		/// The region data will be available via the rcCompactHeightfield::maxRegions
		/// and rcCompactSpan::reg fields.
		///
		/// @warning The distance field must be created using #rcBuildDistanceField before attempting to build regions.
		///
		/// @see rcCompactHeightfield, rcCompactSpan, rcBuildDistanceField, rcBuildRegionsMonotone, rcConfig
		public static unsafe void BuildRegions(RcContext ctx, RcCompactHeightfield chf, int minRegionArea,
			int mergeRegionArea)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS);

			ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_WATERSHED);

			var spanCount = chf.spanCount;
			var scratch = chf.scratch;
			var srcReg = RentRegions(chf);

			var regionId = 1;
			var level = (chf.maxDistance + 1) & ~1;

			// TODO: Figure better formula, expandIters defines how much the
			// watershed "overflows" and simplifies the regions. Tying it to
			// agent radius was usually good indication how greedy it could be.
			// readonly int expandIters = 4 + walkableRadius * 2;
			var expandIters = 8;

			PaintBorderRegions(chf, srcReg, ref regionId);

			var order = RcBuildScratch.Rent(ref scratch.order, spanCount);
			var bucketStarts = SortCellsByLevel(chf, srcReg, order);
			var unvisited = bucketStarts[^1];
			var pending = RcBuildScratch.Rent(ref scratch.pending, spanCount);
			var pendingCount = 0;

			fixed (int* links = chf.links)
			fixed (int* areas = chf.areas)
			fixed (ushort* dist = chf.dist)
			fixed (int* regs = srcReg)
			fixed (int* srcDist = RcBuildScratch.Rent(ref scratch.regionDistances, spanCount))
			fixed (int* stack = RcBuildScratch.Rent(ref scratch.stack, spanCount))
			fixed (int* frontier = RcBuildScratch.Rent(ref scratch.frontier, spanCount))
			{
				var watershed = new Watershed(links, areas, dist, regs, srcDist, stack, frontier);
				var phase = LevelsPerPhase - 1;
				while (level > 0)
				{
					level = level >= 2 ? level - 2 : 0;
					phase = (phase + 1) & (LevelsPerPhase - 1);

					var firstRevealed = bucketStarts[level >> 1];
					var revealed = order.AsSpan(firstRevealed..unvisited);
					unvisited = firstRevealed;
					pending.AsSpan(0, pendingCount).CopyTo(pending.AsSpan(revealed.Length));
					revealed.CopyTo(pending);
					pendingCount += revealed.Length;
					var cells = pending.AsSpan(0, pendingCount);
					if (phase == 0)
					{
						cells.Sort();
					}

					// Expand current regions until no empty connected cells found.
					ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_EXPAND);
					watershed.Expand(expandIters, level, cells);
					ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_EXPAND);

					// Mark new regions with IDs.
					ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FLOOD);
					foreach (var i in cells)
					{
						if (regs[i] == 0 && watershed.Flood(i, level, regionId))
						{
							regionId++;
						}
					}
					ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FLOOD);

					pendingCount = 0;
					foreach (var i in cells)
					{
						if (regs[i] == 0)
						{
							cells[pendingCount++] = i;
						}
					}
				}

				// Expand current regions until no empty connected cells found.
				watershed.Expand(expandIters * 8, 0, pending.AsSpan(0, pendingCount));
			}

			ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_WATERSHED);

			ctx.StartTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FILTER);

			// Merge regions and filter out small regions.
			List<int> overlaps = [];
			chf.maxRegions = MergeAndFilterRegions(ctx, minRegionArea, mergeRegionArea, regionId, chf, srcReg, overlaps);

			// If overlapping regions were found during merging, split those regions.
			if (overlaps.Count > 0)
			{
				ctx.Warn("rcBuildRegions: " + overlaps.Count + " overlapping regions.");
			}

			ctx.StopTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FILTER);
		}

		private static int[] SortCellsByLevel(RcCompactHeightfield chf, int[] srcReg, int[] order)
		{
			var spanCount = chf.spanCount;
			var areas = chf.areas.AsSpan(0, spanCount);
			var dist = chf.dist.AsSpan(0, spanCount);
			var regs = srcReg.AsSpan(0, spanCount);
			var starts = new int[(chf.maxDistance >> 1) + 2];
			for (var i = 0; i < areas.Length; ++i)
			{
				if (areas[i] != RC_NULL_AREA && regs[i] == 0)
				{
					starts[(dist[i] >> 1) + 1]++;
				}
			}
			for (var i = 1; i < starts.Length; ++i)
			{
				starts[i] += starts[i - 1];
			}

			var next = starts.AsSpan(0, starts.Length - 1).ToArray();
			for (var i = 0; i < areas.Length; ++i)
			{
				if (areas[i] != RC_NULL_AREA && regs[i] == 0)
				{
					order[next[dist[i] >> 1]++] = i;
				}
			}
			return starts;
		}

		private static int[] RentRegions(RcCompactHeightfield chf)
		{
			chf.regs = RcBuildScratch.Rent(ref chf.scratch.regions, chf.spanCount);
			Array.Clear(chf.regs, 0, chf.spanCount);
			return chf.regs;
		}

		private static void PaintBorderRegions(RcCompactHeightfield chf, int[] srcReg, ref int id)
		{
			var w = chf.width;
			var h = chf.height;
			if (chf.borderSize > 0)
			{
				// Make sure border will not overflow.
				var bw = Math.Min(w, chf.borderSize);
				var bh = Math.Min(h, chf.borderSize);
				// Paint regions
				PaintRectRegion(0, bw, 0, h, id | RC_BORDER_REG, chf, srcReg);
				id++;
				PaintRectRegion(w - bw, w, 0, h, id | RC_BORDER_REG, chf, srcReg);
				id++;
				PaintRectRegion(0, w, 0, bh, id | RC_BORDER_REG, chf, srcReg);
				id++;
				PaintRectRegion(0, w, h - bh, h, id | RC_BORDER_REG, chf, srcReg);
				id++;
			}
		}

		public static bool BuildLayerRegions(RcContext ctx, RcCompactHeightfield chf, int minRegionArea)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS);

			var w = chf.width;
			var h = chf.height;
			var borderSize = chf.borderSize;
			var id = 1;

			var srcReg = RentRegions(chf);
			var nsweeps = Math.Max(chf.width, chf.height);
			var sweeps = new RcSweepSpan[nsweeps];
			for (var i = 0; i < sweeps.Length; i++)
			{
				sweeps[i] = new RcSweepSpan();
			}

			// Mark border regions.
			PaintBorderRegions(chf, srcReg, ref id);

			var prev = new int[1024];

			// Sweep one line at a time.
			for (var y = borderSize; y < h - borderSize; ++y)
			{
				// Collect spans from this row.
				if (prev.Length <= id * 2)
				{
					prev = new int[id * 2];
				}
				else
				{
					Array.Fill(prev, 0, 0, (id) - (0));
				}

				var rid = 1;

				for (var x = borderSize; x < w - borderSize; ++x)
				{
					ref var c = ref chf.cells[x + y * w];

					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						if (chf.areas[i] == RC_NULL_AREA)
						{
							continue;
						}

						// -x
						var previd = 0;
						var left = chf.links[i * 4 + 0];
						if (left >= 0)
						{
							if ((srcReg[left] & RC_BORDER_REG) == 0 && chf.areas[i] == chf.areas[left])
							{
								previd = srcReg[left];
							}
						}

						if (previd == 0)
						{
							previd = rid++;
							sweeps[previd].rid = previd;
							sweeps[previd].ns = 0;
							sweeps[previd].nei = 0;
						}

						// -y
						var below = chf.links[i * 4 + 3];
						if (below >= 0)
						{
							if (srcReg[below] != 0 && (srcReg[below] & RC_BORDER_REG) == 0 && chf.areas[i] == chf.areas[below])
							{
								var nr = srcReg[below];
								if (sweeps[previd].nei == 0 || sweeps[previd].nei == nr)
								{
									sweeps[previd].nei = nr;
									sweeps[previd].ns++;
									if (prev.Length <= nr)
									{
										Array.Resize(ref prev, prev.Length * 2);
									}

									prev[nr]++;
								}
								else
								{
									sweeps[previd].nei = RC_NULL_NEI;
								}
							}
						}

						srcReg[i] = previd;
					}
				}

				// Create unique ID.
				for (var i = 1; i < rid; ++i)
				{
					if (sweeps[i].nei != RC_NULL_NEI && sweeps[i].nei != 0 && prev[sweeps[i].nei] == sweeps[i].ns)
					{
						sweeps[i].id = sweeps[i].nei;
					}
					else
					{
						sweeps[i].id = id++;
					}
				}

				// Remap IDs
				for (var x = borderSize; x < w - borderSize; ++x)
				{
					ref var c = ref chf.cells[x + y * w];

					for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
					{
						if (srcReg[i] > 0 && srcReg[i] < rid)
						{
							srcReg[i] = sweeps[srcReg[i]].id;
						}
					}
				}
			}

			using (var timerFilter = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_REGIONS_FILTER))
			{
				// Merge monotone regions to layers and remove small regions.
				chf.maxRegions = id;
				if (!MergeAndFilterLayerRegions(ctx, minRegionArea, ref chf.maxRegions, chf, srcReg))
				{
					return false;
				}
			}

			return true;
		}
	}
}
