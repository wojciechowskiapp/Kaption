using System.Drawing;
using System.Linq;
using GI_Subtitles.Services.OCR.Classification;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test;

[TestClass]
public sealed class CentredDialogueTests
{
    private static TextBlock Row(string text, int x, int y, int width, int height) => new()
    {
        Text = text, Score = .99f,
        BoxPoints = [new PointF(x, y), new PointF(x + width, y), new PointF(x + width, y + height), new PointF(x, y + height)]
    };

    [TestMethod]
    [DataRow("KM/H")]
    [DataRow("KMH")]
    [DataRow("87 KM/H")]
    [DataRow("87")]
    public void ChoiceBesideName_AndGaugeBelowDialogue_StayOutOfTheSubtitle(string gauge)
    {
        using var roi = new Mat(240, 1600, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
        [
            Row("Leave the inn.", 1150, 47, 205, 34),
            Row("Porter (a friend in disguise)", 605, 48, 390, 46),
            Row("Delivery", 40, 35, 136, 33),
            Row("The letter will arrive before the first ship.", 375, 111, 850, 30),
            Row("Wait here.", 693, 151, 214, 30),
            Row(gauge, 790, 211, 59, 24)
        ]);
        Assert.AreEqual("Porter (a friend in disguise)", result.NpcName);
        Assert.AreEqual("The letter will arrive before the first ship.\nWait here.", result.DialogueText);
        Assert.AreEqual(2, result.DialogueBlocks.Count);
    }

    [TestMethod]
    public void ASpeedReadApartFromItsUnit_StaysOutOfTheSubtitle()
    {
        using var roi = new Mat(240, 1600, MatType.CV_8UC3, Scalar.Black);
        Assert.AreEqual("Hold on tight!", SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
            [Row("Hold on tight!", 660, 111, 280, 30), Row("87", 770, 208, 40, 26), Row("KM/H", 815, 211, 59, 24)]).DialogueText);
    }

    [TestMethod]
    public void LowerCinematicLineAndCustomCrops_KeepTheCompleteText()
    {
        using var roi = new Mat(300, 1200, MatType.CV_8UC3, Scalar.Black);
        var last = Row("Please don't go.", 370, 260, 460, 32);
        var actual = SpeakerRowTextBlockClassifier.Centred.Classify(roi, [last]);
        Assert.AreEqual("Please don't go.", actual.DialogueText);
        Assert.AreEqual(260f, actual.DialogueBlocks.Single().BoundingRect.Top);
        Assert.AreEqual("Please don't go.", SpeakerRowTextBlockClassifier.Centred.Classify(null, [last]).DialogueText);
    }

    [TestMethod]
    public void ARowReadInThreePieces_KeepsItsFirstWords()
    {
        using var roi = new Mat(240, 1600, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
        [
            Row("before the first", 610, 111, 150, 30), Row("ship leaves the harbour.", 770, 111, 230, 30),
            Row("The letter will arrive", 300, 111, 300, 30), Row("Delivery", 40, 111, 136, 30)
        ]);
        Assert.AreEqual("The letter will arrive before the first ship leaves the harbour.", result.DialogueText.Replace('\n', ' '));
    }

    [TestMethod]
    public void TheEndOfAWideRow_StaysWithIt_AndAChoiceBesideItDoesNot()
    {
        using var roi = new Mat(240, 1600, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
        [
            Row("The letter will arrive before the first", 320, 111, 660, 30), Row("ship leaves the harbour.", 1008, 111, 230, 30),
            Row("Leave the inn.", 1290, 111, 205, 34)
        ]);
        Assert.AreEqual("The letter will arrive before the first ship leaves the harbour.", result.DialogueText.Replace('\n', ' '));
    }

    [TestMethod]
    public void AWideRowReadInTwoPieces_KeepsItsEnd_ThoughNeitherIsInTheMiddle()
    {
        using var roi = new Mat(240, 1000, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
            [Row("The letter will arrive before the first", 10, 111, 640, 25), Row("ship leaves the harbour.", 660, 111, 330, 25)]);
        Assert.AreEqual("The letter will arrive before the first ship leaves the harbour.", result.DialogueText.Replace('\n', ' '));
    }

    // Boxes of a public frame of NTE. The gap to the name is smaller than the sign is tall, and wider than the name's row.
    [TestMethod]
    public void ATallSignBesideTheName_IsNotPartOfTheName()
    {
        using var roi = new Mat(248, 1501, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
        [
            Row("Office", 92, 0, 513, 143), Row("Mr. Bag", 685, 64, 134, 55),
            Row("Welcome to my mailroom. What brings you here today?", 408, 132, 687, 34)
        ]);
        Assert.AreEqual("Mr. Bag", result.NpcName);
    }

    // Measured on a public frame of NTE: a line starts at its final left edge and grows to the right.
    [TestMethod]
    public void ALineBeingTyped_IsReadBeforeItReachesTheMiddle()
    {
        using var roi = new Mat(162, 984, MatType.CV_8UC3, Scalar.Black);
        var result = SpeakerRowTextBlockClassifier.CentredWithJunkFilter.Classify(roi,
        [
            Row("Puzzled Traveller", 410, 45, 172, 29),
            Row("I never found out", 0, 84, 150, 25),
            Row("Have a good day.", 748, 38, 130, 22)
        ]);
        Assert.AreEqual("Puzzled Traveller", result.NpcName);
        Assert.AreEqual("I never found out", result.DialogueText);
    }
}
