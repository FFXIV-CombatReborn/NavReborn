#nullable disable
/*
recast4j copyright (c) 2021 Piotr Piastucki piotr@jtilia.org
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
using NavReborn.Core;
using System;
using static DotRecast.Recast.RcConstants;


namespace DotRecast.Recast
{
	using static RcCommons;


	public static class RcCompacts
	{
		private const int MAX_HEIGHT = RcConstants.RC_SPAN_MAX_HEIGHT;
		private const int MAX_LAYERS = RC_NOT_CONNECTED - 1;

		/// @}
		/// @name Compact Heightfield Functions
		/// @see rcCompactHeightfield
		/// @{
		/// Builds a compact heightfield representing open space, from a heightfield representing solid space.
		///
		/// This is just the beginning of the process of fully building a compact heightfield.
		/// Various filters may be applied, then the distance field and regions built.
		/// E.g: #rcBuildDistanceField and #rcBuildRegions
		///
		/// See the #rcConfig documentation for more information on the configuration parameters.
		///
		/// @see rcAllocCompactHeightfield, rcHeightfield, rcCompactHeightfield, rcConfig
		/// @ingroup recast
		/// 
		/// @param[in,out]	context				The build context to use during the operation.
		/// @param[in]		walkableHeight		Minimum floor to 'ceiling' height that will still allow the floor area 
		/// 									to be considered walkable. [Limit: >= 3] [Units: vx]
		/// @param[in]		walkableClimb		Maximum ledge height that is considered to still be traversable. 
		/// 									[Limit: >=0] [Units: vx]
		/// @param[in]		heightfield			The heightfield to be compacted.
		/// @param[out]		compactHeightfield	The resulting compact heightfield. (Must be pre-allocated.)
		/// @returns True if the operation completed successfully.
		public static RcCompactHeightfield BuildCompactHeightfield(RcContext context, int walkableHeight, int walkableClimb, RcHeightfield heightfield, NavmeshSettings.Filter filtering, RcBuildScratch scratch, bool storeSolid)
		{
			using var timer = context.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_COMPACTHEIGHTFIELD);

			// Fill in header.
			var compactHeightfield = new RcCompactHeightfield
			{
				width = heightfield.width,
				height = heightfield.height,
				borderSize = heightfield.borderSize,
				walkableHeight = walkableHeight,
				walkableClimb = walkableClimb,
				maxRegions = 0,
				bmin = heightfield.bmin,
				bmax = heightfield.bmax,
				scratch = scratch
			};
			compactHeightfield.bmax.Y += walkableHeight * heightfield.ch;
			compactHeightfield.cs = heightfield.cs;
			compactHeightfield.ch = heightfield.ch;

			FillSpans(compactHeightfield, heightfield, filtering, storeSolid);
			ConnectSpans(compactHeightfield);
			return compactHeightfield;
		}

		private static unsafe void FillSpans(RcCompactHeightfield compactHeightfield, RcHeightfield heightfield, NavmeshSettings.Filter filtering, bool storeSolid)
		{
			var xSize = heightfield.width;
			var zSize = heightfield.height;
			var walkableHeight = compactHeightfield.walkableHeight;
			var walkableClimb = compactHeightfield.walkableClimb;
			var scratch = compactHeightfield.scratch;
			var keepLowObstacles = (filtering & NavmeshSettings.Filter.LowHangingObstacles) != 0;
			var removeLedges = (filtering & NavmeshSettings.Filter.LedgeSpans) != 0;
			var removeLowSpans = (filtering & NavmeshSettings.Filter.WalkableLowHeightSpans) != 0;
			var cells = RcBuildScratch.Rent(ref scratch.cells, xSize * zSize);

			var spanCount = 0;
			var previous = scratch.rows[0];
			var current = scratch.rows[1];
			var next = scratch.rows[2];
			current.Load(heightfield, 0, walkableHeight, walkableClimb, keepLowObstacles);
			for (var z = 0; z < zSize; ++z)
			{
				var isInnerRow = z > 0 && z < zSize - 1;
				if (z < zSize - 1)
				{
					next.Load(heightfield, z + 1, walkableHeight, walkableClimb, keepLowObstacles);
				}

				var rowCount = current.starts[xSize];
				RcBuildScratch.Grow(ref scratch.spans, spanCount, spanCount + rowCount);
				RcBuildScratch.Grow(ref scratch.areas, spanCount, spanCount + rowCount);
				fixed (RcSpan* previousSpans = previous.spans, currentSpans = current.spans, nextSpans = next.spans)
				fixed (int* previousStarts = previous.starts, currentStarts = current.starts, nextStarts = next.starts)
				fixed (RcCompactSpan* spans = scratch.spans)
				fixed (int* areas = scratch.areas)
				{
					for (var x = 0; x < xSize; ++x)
					{
						var firstSpan = spanCount;
						var isInner = isInnerRow && x > 0 && x < xSize - 1;
						var end = currentStarts[x + 1];
						for (var i = currentStarts[x]; i < end; ++i)
						{
							var span = currentSpans + i;
							if (span->area == RC_NULL_AREA)
							{
								continue;
							}

							var floor = span->smax;
							var ceiling = i + 1 < end ? span[1].smin : MAX_HEIGHT;
							var isRemoved = removeLowSpans && ceiling - floor < walkableHeight;
							if (!isRemoved && removeLedges)
							{
								var lowest = floor;
								var highest = floor;
								isRemoved = !isInner
									|| HasDrop(currentSpans, currentStarts[x - 1], currentStarts[x], floor, ceiling, walkableHeight, walkableClimb, ref lowest, ref highest)
									|| HasDrop(nextSpans, nextStarts[x], nextStarts[x + 1], floor, ceiling, walkableHeight, walkableClimb, ref lowest, ref highest)
									|| HasDrop(currentSpans, end, currentStarts[x + 2], floor, ceiling, walkableHeight, walkableClimb, ref lowest, ref highest)
									|| HasDrop(previousSpans, previousStarts[x], previousStarts[x + 1], floor, ceiling, walkableHeight, walkableClimb, ref lowest, ref highest)
									|| highest - lowest > walkableClimb;
							}

							if (isRemoved)
							{
								span->area = RC_NULL_AREA;
								continue;
							}

							spans[spanCount].y = Math.Clamp(floor, 0, MAX_HEIGHT);
							spans[spanCount].h = Math.Clamp(ceiling - floor, 0, MAX_HEIGHT);
							areas[spanCount++] = span->area;
						}
						cells[x + z * xSize] = new(firstSpan, spanCount - firstSpan);
					}
				}

				if (storeSolid)
				{
					StoreSolidRow(heightfield, z, current);
				}
				(previous, current, next) = (current, next, previous);
			}

			compactHeightfield.spanCount = spanCount;
			compactHeightfield.cells = cells;
			compactHeightfield.spans = scratch.spans;
			compactHeightfield.areas = scratch.areas;
		}

		private static void StoreSolidRow(RcHeightfield heightfield, int z, RcSpanRow row)
		{
			var xSize = heightfield.width;
			var starts = RcBuildScratch.Rent(ref heightfield.starts, xSize * heightfield.height + 1);
			var first = z == 0 ? 0 : starts[z * xSize];
			for (var x = 0; x <= xSize; ++x)
			{
				starts[z * xSize + x] = first + row.starts[x];
			}

			var count = row.starts[xSize];
			RcBuildScratch.Grow(ref heightfield.spans, first, first + count);
			row.spans.AsSpan(0, count).CopyTo(heightfield.spans.AsSpan(first));
		}

		private static unsafe bool HasDrop(RcSpan* spans, int start, int end, int floor, int ceiling, int walkableHeight, int walkableClimb, ref int lowest, ref int highest)
		{
			var neighborCeiling = start < end ? spans[start].smin : MAX_HEIGHT;
			if (Math.Min(ceiling, neighborCeiling) - floor >= walkableHeight)
			{
				return true;
			}

			for (var i = start; i < end; ++i)
			{
				var neighborFloor = spans[i].smax;
				neighborCeiling = i + 1 < end ? spans[i + 1].smin : MAX_HEIGHT;
				if (Math.Min(ceiling, neighborCeiling) - Math.Max(floor, neighborFloor) < walkableHeight)
				{
					continue;
				}

				var difference = neighborFloor - floor;
				if (difference < -walkableClimb)
				{
					return true;
				}

				if (difference <= walkableClimb)
				{
					lowest = Math.Min(lowest, neighborFloor);
					highest = Math.Max(highest, neighborFloor);
				}
			}
			return false;
		}

		private static unsafe void ConnectSpans(RcCompactHeightfield compactHeightfield)
		{
			var xSize = compactHeightfield.width;
			var zSize = compactHeightfield.height;
			var walkableHeight = compactHeightfield.walkableHeight;
			var walkableClimb = compactHeightfield.walkableClimb;
			var maxLayerIndex = 0;
			compactHeightfield.links = RcBuildScratch.Rent(ref compactHeightfield.scratch.links, compactHeightfield.spanCount * 4);

			fixed (RcCompactCell* cells = compactHeightfield.cells)
			fixed (RcCompactSpan* spans = compactHeightfield.spans)
			fixed (int* links = compactHeightfield.links)
			{
				for (var z = 0; z < zSize; ++z)
				{
					for (var x = 0; x < xSize; ++x)
					{
						var cell = cells[x + z * xSize];
						for (int i = cell.index, ni = cell.index + cell.count; i < ni; ++i)
						{
							var y = spans[i].y;
							var top = y + spans[i].h;
							var con = 0;
							for (var dir = 0; dir < 4; ++dir)
							{
								var link = -1;
								var layer = RC_NOT_CONNECTED;
								var neighborX = x + GetDirOffsetX(dir);
								var neighborZ = z + GetDirOffsetY(dir);
								if (neighborX >= 0 && neighborZ >= 0 && neighborX < xSize && neighborZ < zSize)
								{
									var neighborCell = cells[neighborX + neighborZ * xSize];
									for (var k = 0; k < neighborCell.count; ++k)
									{
										ref var neighbor = ref spans[neighborCell.index + k];
										if (Math.Abs(neighbor.y - y) > walkableClimb || Math.Min(top, neighbor.y + neighbor.h) - Math.Max(y, neighbor.y) < walkableHeight)
										{
											continue;
										}

										if (k > MAX_LAYERS)
										{
											maxLayerIndex = Math.Max(maxLayerIndex, k);
											continue;
										}

										layer = k;
										link = neighborCell.index + k;
										break;
									}
								}
								con |= layer << (dir * 6);
								links[i * 4 + dir] = link;
							}
							spans[i].con = con;
						}
					}
				}
			}

			if (maxLayerIndex > MAX_LAYERS)
			{
				throw new Exception($"rcBuildCompactHeightfield: Heightfield has too many layers {maxLayerIndex} (max: {MAX_LAYERS})");
			}
		}
	}
}
