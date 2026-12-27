using System;
using System.IO;
using System.Reflection;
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
        public void AFileTheAntivirusStopped_IsNotCalledAWindowsBlock()
        {
            Assert.IsTrue(AppControlBlock.TryMatch(new RefusedLoad(@"C:\Kaption\current\Kaption.Core.dll", 0x800700E1), out string file, out bool antivirus));
            Assert.AreEqual("Kaption.Core.dll", file);
            Assert.IsTrue(antivirus);
        }

        [TestMethod]
        public void OtherLoadFailures_AreNotABlock()
        {
            Assert.IsFalse(AppControlBlock.TryMatch(new FileLoadException("in use", "a.dll"), out _));
            Assert.IsFalse(AppControlBlock.TryMatch(new RefusedLoad("a.dll", 0x80070005), out _), "access denied is not App Control");
            Assert.IsFalse(AppControlBlock.TryMatch(new RefusedLoad("a.dll", 0x800411C7), out _), "the code only counts as a Win32 error");
            Assert.IsFalse(AppControlBlock.TryMatch(null, out _));
        }

        [TestMethod]
        public void TheStartProbe_FindsNothingOnAnUnblockedMachine()
        {
            Assert.IsNull(AppControlBlock.FindBlockedReference(typeof(AppControlBlock).Assembly));
            Assert.IsNull(AppControlBlock.FindBlockedLibrary());
        }
    }
}
