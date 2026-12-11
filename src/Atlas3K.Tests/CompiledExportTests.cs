using Atlas3K.Core;
using Atlas3K.Core.Exporters;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Tests;

public class CompiledExportTests
{
    private static readonly ProjectPaths Paths = TestKits.VanillaPaths;
    private static string Vanilla(string relative) => Path.Combine(Paths.TerrainDir, relative);

    [Fact]
    public void CompressedMap_RoundTrips_Synthetic_AllTileModes()
    {
        // 40x20: partial edge tiles; tiles that are constant, palette, base+delta and raw
        var r = new Raster<ushort>(40, 20);
        var rng = new Random(7);
        for (var y = 0; y < 20; y++)
        for (var x = 0; x < 40; x++)
            r[x, y] = x switch
            {
                < 16 => 1234,                                    // constant
                < 32 when y < 16 => (ushort)(100 + (x + y) % 5), // palette
                < 32 => (ushort)(5000 + rng.Next(3000)),         // base+delta (12 bits)
                _ => (ushort)rng.Next(65536),                    // raw
            };
        var bytes = CompressedMap.Encode(r, [0, 0, 0, 0, 1, 0]);
        var back = CompressedMap.Decode(bytes);
        Assert.Equal(r.Data, back.Raster.Data);
        Assert.Equal(bytes, CompressedMap.Encode(back.Raster, back.Header));
    }

    [Fact]
    public void CompressedMap_Vanilla_DecodesToDds_AndReencodesByteIdentical()
    {
        foreach (var (cm, dds) in new[] { ("lf_height_map.compressed_map", "lf_height_map.dds"),
                                          ("lf_sea_height_map.compressed_map", "lf_sea_height_map.dds") })
        {
            if (!File.Exists(Vanilla(cm))) return; // data not available on this machine
            var original = File.ReadAllBytes(Vanilla(cm));
            var map = CompressedMap.Decode(original);
            Assert.Equal(TerrainDds.ReadL16(Vanilla(dds)).Data, map.Raster.Data);
            Assert.Equal(original, CompressedMap.Encode(map.Raster, map.Header, map.Version, map.TileWidth));
        }
    }

    [Fact]
    public void CompressedMap_Vanilla_PatchesClimateAndMeshes_ReencodeByteIdentical()
    {
        if (!Directory.Exists(Paths.TerrainDir)) return;
        var files = new[] { Vanilla("climate_map.cm") }
            .Concat(Directory.GetFiles(Vanilla("height_patches"), "*.compressed_map").Take(10))
            .Concat(Directory.GetFiles(Vanilla("global_meshes"), "*.compressed_map").Take(10));
        foreach (var file in files)
        {
            var original = File.ReadAllBytes(file);
            var map = CompressedMap.Decode(original);
            Assert.Equal(original, CompressedMap.Encode(map.Raster, map.Header, map.Version, map.TileWidth));
        }
    }

    [Fact]
    public void Normalise_MatchesBobFormula()
    {
        var src = new Raster<ushort>(4, 1, [0, 14219, 30000, 44217]);
        var (values, header) = CompiledTerrainExporter.Normalise(src);
        // v = trunc(f32(src - lo) / f32(hi - lo) * 65535), lo = 0, hi = 44217
        Assert.Equal(new ushort[] { 0, 21074, 44463, 65535 }, values.Data);
        Assert.Equal(44217 / 65535f, header[4]);
        Assert.Equal(0f, header[1]);

        var flat = CompiledTerrainExporter.Normalise(new Raster<ushort>(2, 1, [14219, 14219]));
        Assert.All(flat.Values.Data, v => Assert.Equal(0, v));
        Assert.Equal(flat.Header[1], flat.Header[4]);
    }

    private static Raster<ushort> SeaRaster(ushort openSea, ushort max)
    {
        // 100 px: 80 open sea, a ramp of land-side values, one pixel at the maximum
        var data = new ushort[100];
        for (var i = 0; i < 100; i++) data[i] = i < 80 ? openSea : (ushort)(i * 100);
        data[0] = 0;
        data[99] = max;
        return new Raster<ushort>(10, 10, data);
    }

    [Fact]
    public void DetectSeaUnits_TellsDdsFromSourceUnits()
    {
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Dds, CompiledTerrainExporter.DetectSeaUnits(SeaRaster(14219, 65535)).Units);
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Dds, CompiledTerrainExporter.DetectSeaUnits(SeaRaster(14220, 65535)).Units);
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Source, CompiledTerrainExporter.DetectSeaUnits(SeaRaster(9593, 44217)).Units);
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Unknown, CompiledTerrainExporter.DetectSeaUnits(SeaRaster(20000, 65535)).Units);
        // no dominant value (no open sea): unknown
        var noisy = new Raster<ushort>(100, 100, Enumerable.Range(0, 10000).Select(i => (ushort)(i * 6)).ToArray());
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Unknown, CompiledTerrainExporter.DetectSeaUnits(noisy).Units);
    }

    /// <summary>Regression (Dec 2026, river beds and coasts raised on walls): a sea TIF in DDS units (the stock kit's)
    /// must decode to the same heights as the same sea in source units, i.e. CA's: open sea 9593/65535, not 14219/65535.</summary>
    [Fact]
    public void Normalise_SeaInDdsUnits_DecodesLikeSourceUnits()
    {
        static double Decode(ushort v, float[] h) => h[1] + v / 65535.0 * (h[4] - h[1]);
        var dds = SeaRaster(14219, 65535);
        var (values, header) = CompiledTerrainExporter.Normalise(dds, CompiledTerrainExporter.DdsToSourceScale);
        Assert.Equal(dds.Data, values.Data);                 // 0..65535: the .dds bytes stay the TIF's
        Assert.Equal(44217 / 65535f, header[4]);             // CA's header, bit for bit
        Assert.Equal(0f, header[1]);
        Assert.Equal(9593 / 65535.0, Decode(values.Data[50], header), 4);

        // the unscaled build (alpha.6 and earlier) put the open sea 1.48x too high
        var (_, bob) = CompiledTerrainExporter.Normalise(dds);
        Assert.Equal(14219 / 65535.0, Decode(values.Data[50], bob), 4);
    }

    /// <summary>CA's shipped sea DDS read as a DDS-unit TIF (what the stock kit holds) builds CA's compressed header.</summary>
    [Fact]
    public void Normalise_VanillaSeaDdsAsTif_GivesCaHeader()
    {
        if (!File.Exists(Vanilla("lf_sea_height_map.dds"))) return; // data not available on this machine
        var tif = TerrainDds.ReadL16(Vanilla("lf_sea_height_map.dds"));
        var units = CompiledTerrainExporter.DetectSeaUnits(tif);
        Assert.Equal(CompiledTerrainExporter.SeaUnits.Dds, units.Units);
        Assert.Equal(14219, units.Mode);
        var (values, header) = CompiledTerrainExporter.Normalise(tif, CompiledTerrainExporter.DdsToSourceScale);
        var ca = CompressedMap.Decode(File.ReadAllBytes(Vanilla("lf_sea_height_map.compressed_map")));
        Assert.Equal(ca.Header, header);
        Assert.Equal(ca.Raster.Data, values.Data);
    }

    [Fact]
    public void TerrainDds_WriteL16_MatchesVanillaHeader()
    {
        if (!File.Exists(Paths.HeightMapDds)) return;
        var vanilla = File.ReadAllBytes(Paths.HeightMapDds);
        var temp = Path.GetTempFileName();
        try
        {
            TerrainDds.WriteL16(temp, TerrainDds.ReadL16(Paths.HeightMapDds));
            Assert.Equal(vanilla.AsSpan(0, 128).ToArray(), File.ReadAllBytes(temp).AsSpan(0, 128).ToArray());
        }
        finally { File.Delete(temp); }
    }
}
