using System;
using System.Drawing;
using OpenCvSharp;

namespace GI_Subtitles.Services.Assist
{
    // Skip the sample if dialogue owns the engine. Never queue a read.
    public delegate bool AssistLineReader(Mat line, out string text, out float score);

    public enum AssistOutcome
    {
        NotShown,
        // A busy engine provides no evidence about the screen.
        Busy,
        Refused,
        Read,
    }

    public enum AssistRefusal
    {
        None,
        // A look-alike or fading screen can show the anchor without its expected neighbour.
        NothingBeside,
        NotTheShape,
        OutOfRange,
        WrongCap,
        UnknownName,
        Disagrees,
    }

    public abstract record AssistDetail;

    // At is the capture time, even if recognition starts later.
    public readonly record struct AssistReading(string GameId, string ReaderId, AssistOutcome Outcome, AssistRefusal Refusal, int Value,
        string Text, DateTimeOffset At)
    {
        public AssistDetail Detail { get; init; }

        public static AssistReading Nothing(string gameId, string readerId, AssistOutcome outcome, DateTimeOffset at,
            AssistRefusal refusal = AssistRefusal.None) => new AssistReading(gameId, readerId, outcome, refusal, 0, null, at);
    }

    // Tightly packed BGRA rows are valid only for the receiving call.
    public readonly struct AssistPixels
    {
        public AssistPixels(IntPtr data, int width, int height)
        {
            Data = data;
            Width = width;
            Height = height;
        }

        public IntPtr Data { get; }
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;

        public unsafe ReadOnlySpan<byte> Span => new ReadOnlySpan<byte>((void*)Data, Width * Height * 4);

        // The Mat shares the source buffer and must not outlive it.
        public Mat AsMat() => Mat.FromPixelData(Height, Width, MatType.CV_8UC4, Data, Stride);
    }

    // Readers run only with consent. Use the supplied pixels, never capture
    // or wait for OCR, and decline uncertain results.
    public interface IAssistReader : IDisposable
    {
        string Id { get; }

        string LogName { get; }

        // Null means the reader locates its own anchor.
        string Screen { get; }

        int PeriodSeconds { get; }

        // Override for subsecond reads while the screen is visible.
        int PeriodMs => PeriodSeconds * 1000;

        // Skip overlaps unless the reader can mask Kaption's windows.
        bool BlacksOutOwnWindows { get; }

        // Use screen pixels. Return an empty rectangle if the window has no usable area.
        Rectangle Area(Rectangle client, bool fixedPlacesAllowed);

        // Calls run serially off the UI thread. The read delegate is null without an engine.
        AssistReading Look(AssistPixels pixels, System.Drawing.Size client, DateTimeOffset capturedAt, AssistLineReader read);
    }
}
