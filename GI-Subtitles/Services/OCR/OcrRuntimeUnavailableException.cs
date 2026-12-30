using System;

namespace GI_Subtitles.Services.OCR
{
    // Only restarting can retry a cached ONNX Runtime initialization failure.
    internal sealed class OcrRuntimeUnavailableException : Exception
    {
        public OcrRuntimeUnavailableException(string errorCode, string diagnostics, Exception innerException)
            : base(ComposeMessage(errorCode, diagnostics), innerException)
        {
            ErrorCode = errorCode;
            Diagnostics = diagnostics;
        }

        public string ErrorCode { get; }

        public string Diagnostics { get; }

        /// <summary>Keep the first line stable per error code for Sentry grouping.</summary>
        public string Summary => Summarise(ErrorCode);

        private static string Summarise(string errorCode) => string.IsNullOrEmpty(errorCode)
            ? "ONNX Runtime failed to load."
            : $"ONNX Runtime failed to load ({errorCode}).";

        private static string ComposeMessage(string errorCode, string diagnostics) =>
            string.IsNullOrWhiteSpace(diagnostics)
                ? Summarise(errorCode)
                : Summarise(errorCode) + Environment.NewLine + diagnostics;
    }
}
