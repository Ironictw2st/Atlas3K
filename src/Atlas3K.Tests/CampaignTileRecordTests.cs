using Atlas3K.Core.Campaign.TileMapCheck;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Tests;

public class CampaignTileRecordTests
{
    private static string DbDir => TileMapValidator.DefaultDatabaseDir(TestKits.VanillaPaths);

    /// <summary>Every vanilla campaign tile file reads and writes back byte for byte.</summary>
    [Fact]
    public void EveryVanillaTile_RoundTrips()
    {
        var dir = Path.Combine(DbDir, "tiles");
        if (!Directory.Exists(dir)) return;
        var files = Directory.GetFiles(dir, "*.bin");
        Assert.True(files.Length >= 540);
        foreach (var f in files)
        {
            var bytes = File.ReadAllBytes(f);
            var t = CampaignTileRecord.Read(bytes);
            Assert.Equal(Path.GetFileName(f), t.FileName, ignoreCase: true);
            Assert.True(bytes.AsSpan().SequenceEqual(t.ToBytes()), Path.GetFileName(f));
            // The light reader agrees on the shape.
            var light = CampaignTileDatabase.ReadTile(Path.GetFileName(f), bytes);
            Assert.Equal((light.Width, light.Height, light.Mask), (t.Width, t.Height, t.Mask));
        }
    }
}
