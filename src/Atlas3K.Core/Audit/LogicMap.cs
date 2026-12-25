using System.Text;

namespace Atlas3K.Core.Audit;

/// <summary>A map.hex opened for checking and editing: the per-hex fields as arrays, indexed [row * W + col], row 0 = south.
/// Saving writes the changed fields back into the original bytes, so everything this class does not know about stays as it
/// was (an unchanged map saves byte-identical).</summary>
public sealed class LogicMap
{
    public const int Land = 0, Sea = 1, Beach = 2, Cliff = 3;
    /// <summary><see cref="Slot"/> value of a port hex (0 = the main settlement, -1 = none).</summary>
    public const int PortSlot = 1;

    private const int CellSize = 16;
    private static readonly int[][] Dc = [[0, 1, 1, 0, -1, -1], [0, 1, 1, 0, -1, -1]];
    private static readonly int[][] Dr = [[1, 0, -1, -1, -1, 0], [1, 1, 0, -1, 0, 1]];

    private readonly byte[] _raw;
    private readonly int _lists, _grounds, _colours, _cells;   // offsets: region lists, ground lists, region colours, hexes
    private int[]? _order;                                     // after SortRegions: new list position -> original one

    public int W { get; }
    public int H { get; }
    public int N => W * H;
    public string MapName { get; }
    public List<string> LandRegions { get; }
    public List<string> SeaRegions { get; }
    /// <summary>Ground types, land ones first (<see cref="LandGrounds"/> of them), then water.</summary>
    public List<string> Grounds { get; }
    public int LandGrounds { get; }
    public List<string> Climates { get; }

    /// <summary><see cref="Land"/> / Sea / Beach / Cliff.</summary>
    public int[] Terr { get; }
    /// <summary>Index into the land regions, then the sea regions; -1 none.</summary>
    public int[] Region { get; }
    public int[] Imp { get; }
    public int[] Slot { get; }
    public int[] Sprawl { get; }
    /// <summary>Edge masks: bit d = connected towards direction d (see <see cref="Nb"/>).</summary>
    public int[] Road { get; }
    public int[] River { get; }
    public int[] Trade { get; }
    public int[] Bridge { get; }
    /// <summary>Index into <see cref="Grounds"/>; -1 none.</summary>
    public int[] Ground { get; }
    public int[] Climate { get; }
    /// <summary>Neighbour of hex i in direction d (up, up-right, down-right, down, down-left, up-left) at [i * 6 + d]; -1 = off the map.</summary>
    public int[] Nb { get; }

    public static LogicMap Read(string path) => new(File.ReadAllBytes(path));

    public LogicMap(byte[] raw)
    {
        _raw = raw;
        var p = CellSize;
        MapName = "";
        try
        {
            Text();
            MapName = Text();
            _lists = p;
            LandRegions = Texts();
            SeaRegions = Texts();
            _grounds = p;
            Grounds = Texts();
            LandGrounds = Grounds.Count;
            Grounds.AddRange(Texts());
            Climates = Texts();
            Texts();
            Texts();
            _colours = p;
            for (var i = 0; i < 2; i++) { var n = Count(); p += n * 4; }
            W = Int();
            H = Int();
            _cells = p;
        }
        catch (ArgumentException) { throw NotAMap(); }      // read past the end
        if (W <= 0 || H <= 0 || (long)W * H * CellSize + p > raw.Length) throw NotAMap();

        Terr = new int[N]; Region = new int[N]; Imp = new int[N]; Slot = new int[N]; Sprawl = new int[N];
        Road = new int[N]; River = new int[N]; Trade = new int[N]; Bridge = new int[N]; Ground = new int[N]; Climate = new int[N];
        Nb = new int[N * 6];
        for (int i = 0, o = p; i < N; i++, o += CellSize)
        {
            Terr[i] = raw[o] & 3;
            Region[i] = (raw[o + 1] << 5 | raw[o] >> 3) - 1;
            Imp[i] = raw[o + 2] >> 3 & 1;
            Slot[i] = (raw[o + 2] >> 4) - 1;
            Sprawl[i] = raw[o + 3] & 1;
            Road[i] = raw[o + 3] >> 1 & 63;
            Bridge[i] = raw[o + 3] >> 7;
            River[i] = raw[o + 4] & 63;
            Trade[i] = (raw[o + 5] & 15) << 2 | raw[o + 4] >> 6;
            Ground[i] = ((raw[o + 6] & 7) << 4 | raw[o + 5] >> 4) - 1;
            Climate[i] = (raw[o + 7] >> 1) - 1;
            int c = i % W, r = i / W;
            for (var d = 0; d < 6; d++)
            {
                int nc = c + Dc[c & 1][d], nr = r + Dr[c & 1][d];
                Nb[i * 6 + d] = nc >= 0 && nc < W && nr >= 0 && nr < H ? nr * W + nc : -1;
            }
        }

        int Int() { var v = BitConverter.ToInt32(raw, p); p += 4; return v; }
        int Count() { var n = Int(); return n is >= 0 and <= 100_000 ? n : throw NotAMap(); }
        string Text()
        {
            var n = Int();
            if (n < 0 || p + (long)n > raw.Length) throw NotAMap();
            p += n;
            return Encoding.UTF8.GetString(raw, p - n, n);
        }
        List<string> Texts() { var n = Count(); var l = new List<string>(); for (var i = 0; i < n; i++) l.Add(Text()); return l; }
        static InvalidDataException NotAMap() => new("this is not a THREE KINGDOMS map.hex, or the file is incomplete");
    }

    /// <summary>The file's bytes with the current fields. The region border mask is redone only around hexes whose region changed.</summary>
    public byte[] ToBytes()
    {
        var b = (byte[])_raw.Clone();
        var border = new HashSet<int>();
        for (int i = 0, o = _cells; i < N; i++, o += CellSize)
        {
            int region = Region[i] + 1, ground = Ground[i] + 1;
            if (region != (_raw[o + 1] << 5 | _raw[o] >> 3))
            {
                border.Add(i);
                for (var d = 0; d < 6; d++) if (Nb[i * 6 + d] is >= 0 and var j) border.Add(j);
            }
            b[o] = (byte)(_raw[o] & 4 | Terr[i] | (region & 31) << 3);
            b[o + 1] = (byte)(region >> 5);
            b[o + 2] = (byte)(_raw[o + 2] & 7 | Imp[i] << 3 | Slot[i] + 1 << 4);
            b[o + 3] = (byte)(Sprawl[i] | Road[i] << 1 | Bridge[i] << 7);
            b[o + 4] = (byte)(River[i] | (Trade[i] & 3) << 6);
            b[o + 5] = (byte)(Trade[i] >> 2 | (ground & 15) << 4);
            b[o + 6] = (byte)(_raw[o + 6] & 0xf8 | ground >> 4);
            b[o + 7] = (byte)(_raw[o + 7] & 1 | Climate[i] + 1 << 1);
        }
        foreach (var i in border)
        {
            var o = _cells + i * CellSize + 15;
            b[o] = (byte)(_raw[o] & 3 | BorderMask(i) << 2);
        }
        b = WithSortedLists(b);
        // the last four bytes are the CRC-32 of everything before them
        if (b.Length == _cells + N * CellSize + 4) BitConverter.TryWriteBytes(b.AsSpan(b.Length - 4), Crc32(b.AsSpan(0, b.Length - 4)));
        return b;
    }

    private int BorderMask(int i)
    {
        var mask = 0;
        for (var d = 0; d < 6; d++) if (Nb[i * 6 + d] is >= 0 and var j && Region[j] != Region[i]) mask |= 1 << d;
        return mask;
    }

    public string RegionName(int r) =>
        r < 0 ? "(no region)" : r < LandRegions.Count ? LandRegions[r]
        : r < LandRegions.Count + SeaRegions.Count ? SeaRegions[r - LandRegions.Count] : $"region #{r}";

    /// <summary>The hexes that differ from <paramref name="before"/> (the same map, earlier), with what changed in words.</summary>
    public List<(int Cell, string Note)> ChangesSince(LogicMap before)
    {
        var changes = new List<(int, string)>();
        var note = new List<string>();
        for (var i = 0; i < N; i++)
        {
            note.Clear();
            if (Terr[i] != before.Terr[i]) note.Add($"{Name(before.Terr[i])} → {Name(Terr[i])}");
            if (Imp[i] != before.Imp[i]) note.Add(Imp[i] > 0 ? "now impassable" : "now passable");
            Edges("road", before.Road[i], Road[i]);
            Edges("river", before.River[i], River[i]);
            Edges("trade route", before.Trade[i], Trade[i]);
            if (Sprawl[i] != before.Sprawl[i]) note.Add(Sprawl[i] > 0 ? "added to the town area" : "no longer town area");
            if (RegionName(Region[i]) != before.RegionName(before.Region[i])) note.Add($"region {RegionName(Region[i])}");
            if (Ground[i] != before.Ground[i]) note.Add($"ground {(Ground[i] >= 0 && Ground[i] < Grounds.Count ? Grounds[Ground[i]] : "none")}");
            if (Climate[i] != before.Climate[i]) note.Add($"climate {(Climate[i] >= 0 && Climate[i] < Climates.Count ? Climates[Climate[i]] : "none")}");
            if (note.Count > 0) changes.Add((i, string.Join(", ", note)));
        }
        return changes;

        void Edges(string what, int from, int to)
        {
            if (from != to) note.Add(from == 0 ? $"{what} added" : to == 0 ? $"{what} removed" : (to & ~from) != 0 ? $"{what} joined" : $"{what} end cut");
        }
        static string Name(int terrain) => terrain switch { Sea => "sea", Beach => "beach", Cliff => "cliff", _ => "land" };
    }

    // ---------------------------------------------------------------- region order

    /// <summary>True when both region lists are in the order the game's own maps use (byte order of the names).</summary>
    public bool RegionsSorted => Sorted(LandRegions) && Sorted(SeaRegions);

    private static bool Sorted(List<string> l) => l.Zip(l.Skip(1)).All(p => string.CompareOrdinal(p.First, p.Second) <= 0);

    /// <summary>Puts the regions in name order and renumbers every hex. Every file that holds region numbers (pathfinding,
    /// map data, lookup, startpos) has to be built again afterwards.</summary>
    public void SortRegions()
    {
        int land = LandRegions.Count, n = land + SeaRegions.Count;
        var names = LandRegions.Concat(SeaRegions).ToArray();
        var order = Enumerable.Range(0, land).OrderBy(i => names[i], StringComparer.Ordinal)
            .Concat(Enumerable.Range(land, n - land).OrderBy(i => names[i], StringComparer.Ordinal)).ToArray();
        var to = new int[n];
        for (var i = 0; i < n; i++) to[order[i]] = i;
        for (var i = 0; i < N; i++) if (Region[i] >= 0 && Region[i] < n) Region[i] = to[Region[i]];
        for (var i = 0; i < n; i++)
            if (i < land) LandRegions[i] = names[order[i]]; else SeaRegions[i - land] = names[order[i]];
        _order = _order is null ? order : order.Select(i => _order[i]).ToArray();
    }

    /// <summary>The bytes with the two region lists and their colours in the current order (same length as before).</summary>
    private byte[] WithSortedLists(byte[] b)
    {
        if (_order is null) return b;
        var m = new MemoryStream();
        m.Write(b, 0, _lists);
        foreach (var list in new[] { LandRegions, SeaRegions })
        {
            m.Write(BitConverter.GetBytes(list.Count));
            foreach (var s in list)
            {
                var text = Encoding.UTF8.GetBytes(s);
                m.Write(BitConverter.GetBytes(text.Length));
                m.Write(text);
            }
        }
        m.Write(b, _grounds, _colours - _grounds);
        var p = _colours;
        foreach (var (from, count) in new[] { (0, LandRegions.Count), (LandRegions.Count, SeaRegions.Count) })
        {
            var n = BitConverter.ToInt32(b, p);
            m.Write(b, p, 4);
            p += 4;
            for (var i = 0; i < n; i++) m.Write(b, p + 4 * (i < count && n >= count ? _order[from + i] - from : i), 4);
            p += n * 4;
        }
        m.Write(b, p, b.Length - p);
        return m.Length == b.Length ? m.ToArray() : throw new InvalidDataException("the sorted region lists have another length");
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (uint)i;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ c >> 1 : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var x in data) c = CrcTable[(c ^ x) & 255] ^ c >> 8;
        return ~c;
    }
}
