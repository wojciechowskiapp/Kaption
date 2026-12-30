using System;
using System.Drawing;
using System.IO;
using System.Linq;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.OCR.Classification;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Subtitles.Views.Shell.GameDetection;
using static GI_Subtitles.Services.Detection.GameProcessMatch;

namespace GI_Test;

/// <summary>NTE and Silver Palace ship with the app before players can pick them. Listing them must not need new code.</summary>
[TestClass, DoNotParallelize]
public sealed class WaitingGameTests
{
    private const string Wuthering = "Client-Win64-Shipping";

    [TestMethod]
    public void EachGameIsFoundByItsOwnProcess_AndTheOthersKeepTheirs()
    {
        using var _ = Listed();
        Assert.AreEqual("NTE", Match([new RunningProcess("HTGame", 7)], []));
        Assert.AreEqual("SilverPalace", Match([new RunningProcess("SilverPalaceClient-Win64-Shipping", 8)], []));
        // The end of the name is Wuthering Waves' executable, and a page about the game is not the game.
        Assert.IsNull(Match([new RunningProcess(Wuthering, 9)], [new TopWindow(9, "Silver Palace")]));
        Assert.IsNull(Match([new RunningProcess("brave", 10)], [new TopWindow(10, "Neverness to Everness guide")]));
        Assert.AreEqual("WuWa", Match([new RunningProcess(Wuthering, 9)], [new TopWindow(9, "Wuthering Waves")]));
    }

    [TestMethod]
    [DataRow("NTE", "Neverness to Everness")]
    [DataRow("SilverPalace", "Silver Palace")]
    public void EveryPartOfTheAppKnowsTheGame(string id, string name)
    {
        using var _ = Listed();
        GameRegionProfile profile = GameRegionProfile.Get(id);
        Assert.AreEqual(id, profile.GameId);
        Assert.AreEqual(name, profile.DisplayName);
        Assert.AreSame(GameRegistry.Current.Find(name), GameRegistry.Current.FindByWireId(id.ToLowerInvariant()));
        Assert.IsNotNull(GI_Subtitles.Services.Translation.GameDialogueContextFactory.Create(id), "the conversation graph loads");
        Assert.IsInstanceOfType(TextBlockClassifierFactory.Create(id), id == "NTE" ? typeof(SpeakerRowTextBlockClassifier) : typeof(InlineSpeakerClassifier));
    }

    [TestMethod]
    public void ANameSavedForAnotherGameStaysOutOfSilverPalace()
    {
        using var _ = Listed();
        Assert.AreEqual("Player Name, chodź.", GI_Subtitles.Services.Translation.SubtitleComposer.WithPlayerName(
            "Player Name, chodź.", "Lumine", GameRegistry.PlayerNameTokens("SilverPalace")), "the name on the screen goes in instead");
        Assert.AreEqual("Player Name", GameRegistry.PackNameToken("SilverPalace"));
    }

    [TestMethod]
    [DataRow("NTE", 1920, 1080)]
    [DataRow("NTE", 2560, 1440)]
    [DataRow("SilverPalace", 1920, 1080)]
    [DataRow("SilverPalace", 1280, 720)]
    public void TheMeasuredTextIsInsideTheAreaTheAppReads(string id, int width, int height)
    {
        using var _ = Listed();
        var window = new Rectangle(40, 30, width, height);
        var place = DialogueAreaPlacement.Place(GameRegionProfile.Get(id), window, window);
        Assert.AreEqual(PlacementStatus.Placed, place.Status);
        GameRect text = GameRegistry.Current.Find(id).Desktop.Dialogue.Text;
        var letters = Rectangle.FromLTRB((int)(40 + text.X * width), (int)(30 + text.Y * height),
            (int)(40 + (text.X + text.W) * width), (int)(30 + (text.Y + text.H) * height));
        Assert.IsTrue(place.Area.Contains(letters), $"{place.Area} cuts {letters}");
    }

    private static IDisposable Listed()
    {
        var all = ShippedGames.Manifests();
        foreach (string id in new[] { "nte", "silverpalace" })
        {
            GameManifest game = all.SingleOrDefault(m => m.Id == id);
            Assert.IsNotNull(game, $"games/{id}.json is not in the app");
            game.Status = GameManifest.StatusBeta;
        }
        return GameRegistry.Use(GameRegistry.FromManifests(all));
    }
}
