namespace Atlas3K.App;

public static partial class Walkthroughs
{
    private static readonly Tour MapCheckTour = new("mapcheck", "Map check",
    [
        new(null, "Map check",
            "Reads map.hex, the map CAIME edits, and looks for mistakes that crash the game, stop a build or leave part of the map unusable. Press Check to start; checking changes nothing."),
        new("mapcheck.rules", "What it found",
            "Red rows are errors, yellow ones are worth a look. Change shows what is new (+) or solved (−) since the last version of the file. Select a row to read what it does in game."),
        new("mapcheck.places", "Where",
            "Every hex the selected problem is on. Click one to go there."),
        new("mapcheck.map", "The map",
            "The places are ringed. Click a ring to select its problem, drag to move, use the wheel to zoom."),
        new("mapcheck.go", "Go to a hex",
            "Type a hex as column,row. Show in tile map opens the painted map at the same place."),
        new("mapcheck.tools", "Repair",
            "A repair is shown first and written when you press Apply; Undo last repair takes it back. Mark as intended hides what you did on purpose."),
    ]);
}
