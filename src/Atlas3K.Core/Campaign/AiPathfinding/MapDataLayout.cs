using System.Buffers.Binary;
using Atlas3K.Formats.Esf;

namespace Atlas3K.Core.Campaign.AiPathfinding;

/// <summary>
/// Rewrites the area indices of a map_data.esf between CA's 9-bit layout (region | area &lt;&lt; 9, 511 regions) and the
/// 10-bit one (region | area &lt;&lt; 10, 1023 regions) that the game reads with the Script Extender's map_region_bits=10.
/// The file keeps its size: only the area values of MASKED_REGIONS_DATA's run-length array (value, count pairs) and
/// both link arrays of every REGION_AREA_DATA change. REGIONS_DATA's type-0x4f arrays look like area indices (513, 514...)
/// but are string-table indices (climate, ground type, attrition, AOI names); re-encoding them crashes the game's load.
/// </summary>
public static class MapDataLayout
{
    public sealed record Result(byte[] Bytes, int FromBits, int ToBits, int Regions, int Values, int Changed, int LinkArrays);

    public static Result Convert(byte[] mapData, int toBits)
    {
        if (toBits is not (MapDataRegions.StockBits or MapDataRegions.ExtendedBits))
            throw new ArgumentException($"region bits {toBits}: expected {MapDataRegions.StockBits} or {MapDataRegions.ExtendedBits}");
        var tree = EsfTree.Read(mapData);
        var map = MapDataRegions.Read(tree);
        if (map.Problem is { } problem) throw new InvalidDataException(problem);
        if (map.Regions.Count > MapDataRegions.MaxRegions(toBits))
            throw new InvalidDataException($"{map.Regions.Count} regions do not fit the {toBits}-bit layout (most: {MapDataRegions.MaxRegions(toBits)})");
        int fromBits = map.RegionBits, fromMask = (1 << fromBits) - 1, maxAreas = (1 << 16 - toBits) - 1;
        if (map.Regions.FirstOrDefault(r => r.Areas.Count > maxAreas) is { } pieces)
            throw new InvalidDataException($"region {pieces.Key} has {pieces.Areas.Count} separate pieces; the {toBits}-bit layout holds {maxAreas} per region. " +
                "Join pieces, or give some of them to another region (a large non-playable region can be split in two)");

        var bytes = (byte[])mapData.Clone();
        int values = 0, changed = 0;
        void Patch(EsfArray array, int step)
        {
            if (array.Offset < 0) throw new InvalidDataException("array offset unknown");
            var v = array.U16s();
            for (var i = 0; i < v.Length; i += step)
            {
                values++;
                if (v[i] == 0xFFFF) continue;                                // no area
                var key = (ushort)(v[i] & fromMask | v[i] >> fromBits << toBits);
                if (key == v[i]) continue;
                changed++;
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(array.Offset + 2 * i), key);
            }
        }
        Patch(tree.Root.Descendants("MASKED_REGIONS_DATA").First().Children.OfType<EsfArray>().Last(), 2);
        var links = tree.Root.Descendants("REGION_AREA_DATA").SelectMany(r => r.Children.OfType<EsfArray>()).ToList();
        foreach (var array in links) Patch(array, 1);
        return new Result(bytes, fromBits, toBits, map.Regions.Count, values, changed, links.Count);
    }
}
