using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Startup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// Windows App Control (Smart App Control on Windows 11) refusing a Kaption file: KAPTION-DESKTOP-4/5, where the
    /// blocked OpenCvSharp.dll left Kaption running with no window. The codes come from winerror.h.
    /// </summary>
    [TestClass]
    public class AppControlBlockTests
    {
        private sealed class RefusedLoad : FileLoadException
        {
            public RefusedLoad(string fileName, uint hresult) : base("Could not load file or assembly.", fileName)
                => HResult = unchecked((int)hresult);
        }

        [TestMethod]
        [DataRow(@"C:\Users\x\AppData\Local\Kaption\current\OpenCvSharp.dll")]
        [DataRow(@"C:\Users\Kowalski, Jan\AppData\Local\Kaption\current\OpenCvSharp.dll")]
        public void TheObservedRefusal_NamesTheFile(string path)
        {
            var ex = new RefusedLoad(path, 0x800711C7);

            Assert.IsTrue(AppControlBlock.TryMatch(ex, out string file));
            Assert.AreEqual("OpenCvSharp.dll", file);
        }

        [TestMethod]
        public void ARefusalInsideAnotherException_IsFound()
        {
            // Smart App Control's reputation verdict (ERROR_SYSTEM_INTEGRITY_REPUTATION_UNATTAINABLE, 4581), wrapped.
            var ex = new TargetInvocationException(new RefusedLoad("OpenCvSharp, Version=4.11.0.0, Culture=neutral", 0x800711E5));

            Assert.IsTrue(AppControlBlock.TryMatch(ex, out string file));
            Assert.AreEqual("OpenCvSharp.dll", file);
        }

        [TestMethod]
        public void ABlockedReaderLibrary_IsFoundFromItsText()
        {
            // The runtime keeps the reason of a native load only in the message, in the language of Windows.
            var ex = new DllNotFoundException(@"Unable to load DLL 'C:\Kaption\current\OpenCvSharpExtern.dll' or one of its " +
                "dependencies: Zasady kontroli aplikacji zablokowały ten plik. (0x800711C7)");

            Assert.IsTrue(AppControlBlock.TryMatch(ex, out string file, out bool antivirus));
            Assert.AreEqual("OpenCvSharpExtern.dll", file);
            Assert.IsFalse(antivirus);
        }

        [TestMethod]
        public void OtherReaderLoads_CanCarryTheWindowsCodeOnlyInTheLoaderMessage()
        {
            var managed = new FileLoadException("Windows (0x800711C7)", @"C:\Kaption\current\PaddleOCRSharp.dll");
            Assert.AreEqual("PaddleOCRSharp.dll", AppControlBlock.Find(managed)?.File);
            var native = new DllNotFoundException("Unable to load DLL 'onnxruntime' (0x800711C7)");
            Assert.AreEqual("onnxruntime.dll", AppControlBlock.Find(native)?.File);
        }

        [TestMethod]
        public void ABlockedGpuLibraryAllowsOneProcessorAttemptWithoutHidingOtherRefusals()
        {
            var gpu = new DllNotFoundException(@"C:\onnxruntime\DirectML.dll (0x800711C7)");
            Assert.AreEqual("DirectML.dll", AppControlBlock.Find(gpu)?.File);
            Assert.IsNull(AppControlBlock.Find(new DllNotFoundException("MyDirectML.dll (0x800711C7)"))?.File);
            Assert.IsNull(AppControlBlock.Find(new DllNotFoundException("onnxruntime.dll or DirectML.dll (0x800711C7)"))?.File);
            Assert.AreEqual("cpu", GI_Subtitles.Views.SettingsWindow.BuildReader(true, useGpu => useGpu ? throw gpu : "cpu"));
            var shared = new DllNotFoundException("onnxruntime.dll (0x800711C7)");
            Assert.AreEqual("onnxruntime.dll", AppControlBlock.Find(new AggregateException(gpu, shared))?.File);
            Assert.ThrowsExactly<DllNotFoundException>(() =>
                GI_Subtitles.Views.SettingsWindow.BuildReader(true, useGpu => useGpu ? throw shared : "cpu"));
            var failed = Assert.ThrowsExactly<AggregateException>(() =>
                GI_Subtitles.Views.SettingsWindow.BuildReader<string>(true, useGpu =>
                {
                    if (useGpu) throw gpu;
                    throw new InvalidOperationException();
                }));
            Assert.AreEqual("DirectML.dll", AppControlBlock.Find(failed)?.File);
        }

        [TestMethod]
        public void DirectMLBlockedWithOnlyALoaderMessage_TriesTheProcessorOnlyForAnUnambiguousName()
        {
            const string blocked = "DirectML.dll (0x800711C7)";
            foreach (var error in new Exception[] { new FileLoadException(blocked), new BadImageFormatException(blocked) })
                Assert.AreEqual("cpu", GI_Subtitles.Views.SettingsWindow.BuildReader(true, gpu => gpu ? throw error : "cpu"));

            var unnamed = new FileLoadException("Windows (0x800711C7)");
            var ambiguous = new BadImageFormatException("onnxruntime.dll or " + blocked);
            Assert.ThrowsExactly<FileLoadException>(() =>
                GI_Subtitles.Views.SettingsWindow.BuildReader(true, gpu => gpu ? throw unnamed : "cpu"));
            Assert.ThrowsExactly<BadImageFormatException>(() =>
                GI_Subtitles.Views.SettingsWindow.BuildReader(true, gpu => gpu ? throw ambiguous : "cpu"));
            Assert.IsNull(AppControlBlock.Find(new FileLoadException("PaddleOCRSharp.dll or " + blocked))?.File);
            Assert.AreEqual("onnxruntime.dll", AppControlBlock.Find(new FileLoadException(blocked, "onnxruntime.dll"))?.File);
        }

        [TestMethod]
        public void APeriodAfterADllCanEndASentenceButNotAnotherFileName()
        {
            static string Blocked(string message) => AppControlBlock.Find(new FileLoadException(message + " (0x800711C7)"))?.File;
            Assert.AreEqual("DirectML.dll", Blocked("Blocked DirectML.dll."));
            Assert.IsNull(Blocked("Blocked DirectML.dll.bak."));
            Assert.IsNull(Blocked(@"Blocked DirectML.dll\component."));
            Assert.IsNull(Blocked("Tried DirectML.dll. Blocked Elsewhere.dll."));
        }

        [TestMethod]
        public void DirectMLBlockedAndRequestedCpuModelUnavailable_StartsCompatibilityModelOnCpu()
        {
            var attempts = new List<(string, bool)>();
            var reader = GI_Subtitles.Views.SettingsWindow.BuildReaderForInput(
                "EN", OcrModelProfiles.RecommendedId, true, (profile, gpu) =>
                {
                    attempts.Add((profile.Id, gpu));
                    if (gpu) throw new DllNotFoundException("DirectML.dll (0x800711C7)");
                    if (profile.Id == OcrModelProfiles.RecommendedId) throw new FileNotFoundException("Missing model");
                    return profile.Id;
                });
            Assert.AreEqual(OcrModelProfiles.CompatibilityId, reader);
            CollectionAssert.AreEqual(new[]
            {
                (OcrModelProfiles.RecommendedId, true),
                (OcrModelProfiles.RecommendedId, false),
                (OcrModelProfiles.CompatibilityId, false)
            }, attempts);
        }

        [TestMethod]
        public void ABlockedReaderBehindOtherLoadErrors_StillNamesTheWindowsBlock()
        {
            var native = new DllNotFoundException("OpenCvSharpExtern (0x8007007E), OpenCvSharpExtern (0x800711C7)");
            var failure = new Exception("Failed to load both OCR models",
                new TypeInitializationException("OpenCvSharp.Internal.NativeMethods", native));
            var loaders = new ReflectionTypeLoadException([], [new FileNotFoundException(), failure]);
            foreach (var error in new[] { failure, new AggregateException(new IOException(), failure), loaders })
            {
                var block = AppControlBlock.Find(error);
                Assert.IsNotNull(block);
                Assert.AreEqual("OpenCvSharpExtern.dll", block.File);
                Assert.AreEqual("app-control", block.Context);
                Assert.AreEqual("smart-app-control", block.HelpAnchor);
                Assert.AreEqual(0x800711C7u, block.Code);
            }
        }

        [TestMethod]
        [DataRow(4551, false)]
        [DataRow(1260, false)]
        [DataRow(577, false)]
        [DataRow(226, true)]
        public void AWindowsLoaderErrorUsesTheRightHelp(int code, bool antivirus)
        {
            var error = new TargetInvocationException(new System.ComponentModel.Win32Exception(code));
            Assert.IsTrue(AppControlBlock.TryMatch(error, out _, out bool actual));
            Assert.AreEqual(antivirus, actual);
        }

        [TestMethod]
        public void APolicyErrorInsideALibraryLoad_IsRecognisedOnlyOnThatBranch()
        {
            var refused = new System.ComponentModel.Win32Exception(4551);
            var load = new FileLoadException("reader", "PaddleOCRSharp.dll", new TargetInvocationException(refused));
            var error = new AggregateException(new IOException(), load);
            var block = AppControlBlock.Find(error, requireLibraryLoad: true);
            Assert.AreEqual("app-control", block?.Context);
            Assert.AreEqual("PaddleOCRSharp.dll", block.File);
            Assert.AreEqual("antivirus", AppControlBlock.Find(new DllNotFoundException("DirectML",
                new System.ComponentModel.Win32Exception(225)), requireLibraryLoad: true)?.Context);
            Assert.IsNull(AppControlBlock.Find(new AggregateException(new FileLoadException(), refused), requireLibraryLoad: true),
                "A different task could be opening an external program.");
        }

        [TestMethod]
        public void AFileTheAntivirusStopped_IsNotCalledAWindowsBlock()
        {
            var refusal = AppControlBlock.Find(new RefusedLoad(@"C:\Kaption\current\Kaption.Core.dll", 0x800700E1));
            Assert.AreEqual("Kaption.Core.dll", refusal?.File);
            Assert.IsTrue(refusal.Antivirus);
            Assert.AreEqual("defender", refusal.HelpAnchor);
        }

        [TestMethod]
        public void OtherLoadFailures_AreNotABlock()
        {
            Assert.IsFalse(AppControlBlock.TryMatch(new FileLoadException("in use", "a.dll"), out _));
            Assert.IsFalse(AppControlBlock.TryMatch(new RefusedLoad("a.dll", 0x80070005), out _), "access denied is not App Control");
            Assert.IsFalse(AppControlBlock.TryMatch(new RefusedLoad("a.dll", 0x800411C7), out _), "the code only counts as a Win32 error");
            Assert.IsNull(AppControlBlock.Find(new Exception("A log might mention 0x800711C7")));
            Assert.IsNull(AppControlBlock.Find(new System.ComponentModel.Win32Exception(5)));
            Assert.IsNull(AppControlBlock.Find(new System.ComponentModel.Win32Exception(1260), requireLibraryLoad: true),
                "A blocked external program should not close Kaption.");
            Assert.IsFalse(AppControlBlock.TryMatch(null, out _));
        }

        [TestMethod]
        [DataRow("pl-PL")]
        [DataRow("en-US")]
        public void BothWarningActionsFitWhenTextIsDoubled(string lang) => RenderTestKit.RunSta(() =>
        {
            var host = RenderTestKit.LoadLooseWindow("Views/ModernDialog.xaml", lang, out var window);
            var close = (Button)window.FindName("SecondaryButton");
            var help = (Button)window.FindName("PrimaryButton");
            close.Visibility = Visibility.Visible;
            close.Content = host.FindResource("Common_Close");
            help.Content = host.FindResource("Dialog_AppControlBlocked_Open");
            close.FontSize *= 2;
            help.FontSize *= 2;
            RenderTestKit.Layout(host, window.Width);

            Rect Bounds(FrameworkElement element) =>
                element.TransformToAncestor(host).TransformBounds(new Rect(element.RenderSize));
            var visible = Bounds((FrameworkElement)close.Parent);
            visible.Intersect(new Rect(host.RenderSize));
            var closeBox = Bounds(close);
            var helpBox = Bounds(help);
            foreach (var (button, box) in new[] { (close, closeBox), (help, helpBox) })
            {
                Assert.IsTrue(box.Width > 0 && box.Height > 0 && visible.Contains(box),
                    $"{button.Content} must be fully visible");
            }
            var overlap = Rect.Intersect(closeBox, helpBox);
            Assert.IsFalse(overlap.Width > 0 && overlap.Height > 0, "The warning actions overlap.");
        });

        [TestMethod]
        public void TheStartProbe_FindsNothingOnAnUnblockedMachine()
        {
            Assert.IsNull(AppControlBlock.FindBlockedReference(typeof(AppControlBlock).Assembly));
            Assert.IsNull(AppControlBlock.FindBlockedLibrary());
        }
    }
}
