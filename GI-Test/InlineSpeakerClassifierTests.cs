using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.OCR.Classification;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test;

[TestClass]
[DoNotParallelize]
public sealed class InlineSpeakerClassifierTests
{
    private static TextBlock Row(string text, int x, int y, int w) => new()
    {
        Text = text, Score = .97f,
        BoxPoints = [new PointF(x, y), new PointF(x + w, y), new PointF(x + w, y + 23), new PointF(x, y + 23)]
    };

    private static readonly ITextBlockClassifier Reader = InlineSpeakerClassifier.WithJunkFilter;

    [TestMethod]
    public void MixedRow_PreservesTheQuestionAndItsContinuation()
    {
        const string text = "Lila | Porter: Is the train at 19:45 still";
        TextBlock top = Row(text, 80, 14, 530);
        var result = Reader.Classify(null, [Row("running today?", 232, 45, 205), top, Row("×", 638, 0, 10)]);
        Assert.AreEqual("Lila | Porter", result.NpcName);
        Assert.AreEqual("Is the train at 19:45 still\nrunning today?", result.DialogueText);
        var speaker = result.NpcBlocks.Single();
        var body = result.DialogueBlocks.First();
        Assert.AreEqual(.97f, body.Confidence);
        Assert.IsTrue(speaker.IsNpcText && !body.IsNpcText);
        Assert.AreEqual(80f, speaker.BoundingRect.Left);
        Assert.AreEqual(610f, body.BoundingRect.Right, .1f);
        Assert.AreEqual(speaker.BoundingRect.Right, body.BoundingRect.Left, .1f);
        Assert.AreEqual(body.BoundingRect.Left, body.BoxPoints[0].X);
        Assert.AreEqual(text, top.Text);
        Assert.AreEqual(80f, top.BoxPoints[0].X);
    }

    [TestMethod]
    public void DetachedNameAndBody_IgnoreOrderAndKeepTheBodyPosition()
    {
        var result = Reader.Classify(null, [Row("Last call.", 291, 30, 180), Row("Lou | Guide:", 120, 27, 159)]);
        Assert.AreEqual("Lou | Guide", result.NpcName);
        Assert.AreEqual("Last call.", result.DialogueText);
        Assert.AreEqual(291f, result.DialogueBlocks.Single().BoundingRect.Left);
    }

    [TestMethod]
    public void DetachedPunctuation_KeepsTheRoleAndTheStartOfSpeech()
    {
        var result = Reader.Classify(null, [
            Row("Hugin", 30, 20, 70), Row("|", 110, 20, 3), Row("Partner", 122, 20, 80),
            Row(":", 204, 20, 5), Row("Yes.", 221, 20, 50)
        ]);
        Assert.AreEqual("Hugin | Partner", result.NpcName);
        Assert.AreEqual("Yes.", result.DialogueText);
        Assert.AreEqual(221f, result.DialogueBlocks.Single().BoundingRect.Left);
    }

    [TestMethod]
    public void GoldNameWithoutRole_WhiteTextStaysInTheDialogue()
    {
        using var frame = new Mat(58, 512, MatType.CV_8UC3, Scalar.Black);
        Cv2.Rectangle(frame, new OpenCvSharp.Rect(35, 18, 110, 22), new Scalar(142, 223, 245), -1);
        Cv2.Rectangle(frame, new OpenCvSharp.Rect(158, 18, 290, 22), Scalar.White, -1);
        var result = Reader.Classify(frame, [Row("Rowan: The ferry is here.", 35, 18, 413)]);
        Assert.AreEqual("Rowan", result.NpcName);
        Assert.AreEqual("The ferry is here.", result.DialogueText);
    }

    // A video stream washes the gold out of thin letters. The label is still warmer than the white speech beside it.
    [TestMethod]
    public void PaleGoldName_IsToldApartByTheSpeechBesideIt()
    {
        using var frame = new Mat(58, 512, MatType.CV_8UC3, Scalar.Black);
        Cv2.Rectangle(frame, new OpenCvSharp.Rect(35, 18, 82, 22), new Scalar(166, 194, 194), -1);
        Cv2.Rectangle(frame, new OpenCvSharp.Rect(150, 18, 290, 22), Scalar.White, -1);
        var result = Reader.Classify(frame, [Row("Rowan: The ferry is here.", 35, 18, 413)]);
        Assert.AreEqual("Rowan", result.NpcName);
        Assert.AreEqual("The ferry is here.", result.DialogueText);
    }

    // Warm light tints the whole row, so colour alone proves nothing.
    [TestMethod]
    public void WarmSceneryBehindTheWholeRow_DoesNotMakeAName()
    {
        using var frame = new Mat(58, 512, MatType.CV_8UC3, new Scalar(142, 223, 245));
        var result = Reader.Classify(frame, [Row("Notice: Bring a ticket.", 35, 18, 413)]);
        Assert.AreEqual("", result.NpcName);
        Assert.AreEqual("Notice: Bring a ticket.", result.DialogueText);
    }

    [TestMethod]
    [DataRow("Meet me at 14:55, by the platform.")]
    [DataRow("Notice: Bring a ticket.")]
    [DataRow("Do you know: who's coming?")]
    [DataRow("The ratio is 1:3.")]
    [DataRow("https://example.net")]
    [DataRow("Lila | Porter:")]
    public void NoReliableBody_DoesNotInventASpokenLine(string text)
    {
        using var frame = new Mat(78, 650, MatType.CV_8UC3, Scalar.White);
        var result = Reader.Classify(frame, [Row(text, 40, 4, 491)]);
        if (text.EndsWith(':')) Assert.AreEqual("", result.DialogueText);
        else Assert.AreEqual(text, result.DialogueText);
    }

    [TestMethod]
    public void OnlyTheFirstRowCanProvideASpeaker()
    {
        var result = Reader.Classify(null, [Row("The sign said", 20, 40, 160), Row("Ada | Pilot: depart now.", 25, 82, 280)]);
        Assert.AreEqual("", result.NpcName);
        Assert.AreEqual("The sign said\nAda | Pilot: depart now.", result.DialogueText);
    }

    [TestMethod]
    public void InvalidBoxes_AndEmptyFrames_DoNotReuseTheLastCaption()
    {
        var bad = Row("Ada | Pilot: A stale line.", 5, 6, 0);
        Assert.AreEqual("", Reader.Classify(null, [bad, new TextBlock(), null]).DialogueText);
        Assert.AreEqual("", Reader.Classify(null, null).NpcName);
    }

    [TestMethod]
    public void SelectionComesFromTheProfileAndLeavesOtherGamesAlone()
    {
        var game = GameManifestLoader.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(
            RenderTestKit.RepoRoot(), "GI-Test", "Fixtures", "games", "fixturegame.json")));
        game.Desktop.Vision = new GameVision { Classifier = "inline-speaker", OcrJunkFilter = true };
        var before = TextBlockClassifierFactory.Create("Genshin");
        using (GameRegistry.Use(GameRegistry.FromManifests(ShippedGames.Manifests().Append(game))))
        {
            Assert.AreSame(Reader, TextBlockClassifierFactory.Create(game.GameId));
            Assert.AreSame(before, TextBlockClassifierFactory.Create("Genshin"));
        }
    }
}
