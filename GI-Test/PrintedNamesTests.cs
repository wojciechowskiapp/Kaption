using System.Collections.Generic;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

/// <summary>The game prints names the player chose. A subtitle must show them, never the pack's placeholder.</summary>
[TestClass]
public sealed class PrintedNamesTests
{
    private static PrintedNames Names() => new(
    [
        new GamePrintedName { Token = "Player Name", Role = "Captain" },
        new GamePrintedName { Token = "Partner Name", Role = "Mate" },
    ]);

    [TestMethod]
    public void TheSpeakerLabelTeachesBothNames()
    {
        var names = Names();
        Assert.AreEqual("Player Name | Captain", names.Speaker("Nela | Captain", "Hi."), "the conversation graph knows the pack's spelling");
        Assert.AreEqual("Partner Name | Mate", names.Speaker("Old Tom |Mate", "Hello."));
        Assert.AreEqual("Nela, gdzie jest Old Tom?", names.Fill("Player Name, gdzie jest Partner Name?", "", ""));
    }

    [TestMethod]
    [DataRow("Ewan | Rising Captain")]
    [DataRow("Captain")]
    [DataRow("| Captain")]
    [DataRow("Wait, what? | Captain")]
    [DataRow("")]
    public void AnotherSpeakerKeepsTheirName(string label)
    {
        var names = Names();
        Assert.AreEqual(label, names.Speaker(label, "Hi."));
        Assert.AreEqual("Player Name!", names.Fill("Player Name!", "", ""));
    }

    [TestMethod]
    public void OneMisreadLabelRenamesNobody()
    {
        var names = Names();
        names.Speaker("Nela | Captain", "We leave at dawn.");
        foreach (string typed in new[] { "Get", "Get the lamp", "Get the lamp first.", "Get the lamp first." }) names.Speaker("Ne1a | Captain", typed);
        Assert.AreEqual("Nela!", names.Fill("Player Name!", "", ""), "one line read four times is still one label");
        names.Speaker("Mira | Captain", "Who are you?");
        names.Speaker("Mira | Captain", "I asked first.");
        Assert.AreEqual("Mira!", names.Fill("Player Name!", "", ""), "two lines agree: another save");
    }

    [TestMethod]
    public void TheFirstLineCorrectsItsOwnMisreadLabel()
    {
        var names = Names();
        foreach (string label in new[] { "Ne1a", "Nela", "Nela" }) names.Speaker(label + " | Captain", "We leave at dawn.");
        Assert.AreEqual("Nela!", names.Fill("Player Name!", "", ""));
    }

    [TestMethod]
    public void AFlickeringFirstLetterIsNoNewLine()
    {
        const string key = "Player Name, come here.", pl = "Player Name, chodź tu.";
        var names = Names();
        foreach (string line in new[] { "l asked first.", "I asked first." }) names.Speaker("Victcr | Captain", line);
        Assert.AreEqual("Victor, chodź tu.", names.Fill(pl, key, "Victor, come here."), "one line is no proof");
    }

    [TestMethod]
    public void AMisreadFirstLabelLosesToTheNameInTheLine()
    {
        const string key = "Player Name, come here.", pl = "Player Name, chodź tu.";
        var names = Names();
        names.Speaker("Victcr | Captain", "We leave at dawn.");
        Assert.AreEqual("Victor, chodź tu.", names.Fill(pl, key, "Victor, come here."));
        names.Speaker("Victor | Captain", "Get the lamp first.");
        names.Speaker("Victor | Captain", "Now we can go.");
        Assert.AreEqual("Victor, chodź tu.", names.Fill(pl, key, "Victcr, come here."), "once two labels agreed, a misread line loses");
    }

    [TestMethod]
    [DataRow("I came back for Partner Name.", "I came back\nfor Tom.", "Tom")]
    [DataRow("Partner Name, wait!", "Old Tom, wait!", "Old Tom")]
    [DataRow("This is Partner Name's lamp.", "This is Tom's lamp.", "Tom")]
    [DataRow("A road for me and Partner Name... and for you.", "A road for me and Tom... and for you.", "Tom")]
    [DataRow("I came back for Partner Name today.", "I came back for Old\nTom today.", "Old Tom")]
    [DataRow("Goodbye, Partner Name.", "Goodbye, Tom.", "Tom")]
    public void ANameNobodySpokeUnderYetComesFromTheLine(string key, string read, string name) =>
        Assert.AreEqual(name + "?", Names().Fill("Partner Name?", key, read));

    [TestMethod]
    [DataRow("Mira, what do you think?", "Mira", DisplayName = "another save: the line is right, the memory is old")]
    [DataRow("Ne1a, what do you think?", "Nela", DisplayName = "a misread letter: the known spelling stays")]
    [DataRow("what do you think?", "Nela", DisplayName = "the name was not read")]
    public void TheNameInTheLineWinsOverAnOldOne(string read, string name)
    {
        var names = Names();
        names.Speaker("Nela | Captain", "We leave at dawn.");
        names.Speaker("Nela | Captain", "Get the lamp first.");
        Assert.AreEqual(name + ", co myślisz?", names.Fill("Player Name, co myślisz?", "Player Name, what do you think?", read));
    }

    [TestMethod]
    public void AnUnfinishedLineWaitsForTheName()
    {
        var names = Names();
        Assert.IsTrue(names.Lacks("Czekaj, Partner Name!", "Partner Name, wait for me!", "To"));
        Assert.IsFalse(names.Lacks("Czekaj na mnie!", "Wait for me!", "Wait"));
        names.Speaker("Tom | Mate", "Hello.");
        Assert.IsFalse(names.Lacks("Czekaj, Partner Name!", "Partner Name, wait for me!", "To"));
    }

    [TestMethod]
    public void AHalfTypedNameIsNeverShown()
    {
        const string key = "Goodbye, Player Name.", pl = "Żegnaj, Player Name.";
        var names = Names();
        Assert.IsTrue(names.Lacks(pl, key, "Goodbye, Alex"));
        names.Speaker("Alexander | Captain", "Hello.");
        Assert.AreEqual("Żegnaj, Alexander.", names.Fill(pl, key, "Goodbye, Alex"));
        Assert.IsTrue(names.Lacks(pl, key, "Goodbye, Mi"), "another save");
        Assert.AreEqual("Żegnaj, Mira.", names.Fill(pl, key, "Goodbye, Mira."));
    }

    [TestMethod]
    [DataRow("Player Name | Kapitan", "Nela | Kapitan", DisplayName = "the label above the line")]
    [DataRow("Player Name, chodź!", "Nela, chodź!", DisplayName = "a line guessed before it was read")]
    public void WithoutTheNameNothingIsShown(string pack, string shown)
    {
        var names = Names();
        Assert.AreEqual("", names.Shown(pack, "", ""));
        names.Speaker("Nela | Captain", "Hello.");
        Assert.AreEqual(shown, names.Shown(pack, "", ""));
        Assert.AreEqual("Rybak", names.Shown("Rybak", "", ""), "a line without a name stays");
    }

    [TestMethod]
    public void ALineWithBothNamesIsFoundInThePack()
    {
        const string key = "Partner Name and Player Name left at dawn.";
        var pack = new Dictionary<string, string> { [key] = "Partner Name i Player Name wyszli o świcie.", ["Tom left at dawn."] = "Tom wyszedł o świcie." };
        var matcher = new OptimizedMatcher(pack, "EN") { NameStandIns = ["Player Name", "Partner Name"] };
        var resolver = new SubtitleResolver();
        resolver.SetNames([("Nela", "Player Name"), ("Maximilian", "Partner Name")]);
        Assert.AreEqual(key, resolver.Resolve("Maximilian and Nela left at dawn.", "", null, matcher, pack).Key);
        Assert.AreEqual("Tom left at dawn.", resolver.Resolve("Tom left at dawn.", "", null, matcher, pack).Key, "a real character of that name");
    }
}
