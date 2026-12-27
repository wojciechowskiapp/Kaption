using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GI_Subtitles.Services.Startup;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// Windows stops drawing a process's windows for good (KAPTION-DESKTOP-8/9). Kaption may start itself again once: a loop
    /// would close and open it over the game for as long as the fault lasts.
    /// </summary>
    [TestClass]
    public class DrawingRecoveryTests
    {
        private static Exception DrawingStopped() => new COMException("UCEERR_RENDERTHREADFAILURE", unchecked((int)0x88980406));

        [TestMethod]
        public void KaptionStartsItselfAgainOnce_ThenTellsThePlayer()
        {
            var started = new List<string>();
            int told = 0;
            DrawingRecovery Copy(params string[] args) => new(args,
                startAgain: (arguments, _) => { started.Add(arguments); return true; }, tellPlayer: _ => told++);

            // One failure throws from every window, more than once.
            var first = Copy();
            for (int i = 0; i < 6; i++) Assert.IsTrue(first.Handle(DrawingStopped()));
            Assert.HasCount(1, started);
            Assert.AreEqual(0, told);

            // The copy it started, with exactly the arguments it was given, meets the same fault.
            var second = Copy(started[0].Split(' '));
            for (int i = 0; i < 6; i++) Assert.IsTrue(second.Handle(DrawingStopped()));
            Assert.HasCount(1, started, "never a second time by itself");
            Assert.AreEqual(1, told);

            // Windows would not start the new copy: this one stays and says so.
            var stuck = new DrawingRecovery([], startAgain: (_, _) => false, tellPlayer: _ => told++);
            Assert.IsTrue(stuck.Handle(DrawingStopped()));
            Assert.AreEqual(2, told);

            Assert.IsFalse(Copy().Handle(new COMException("another fault", unchecked((int)0x80004005))));
        }

        /// <summary>
        /// WPF says the same thing with two everyday exception types. Missing them leaves the old line on the game; taking
        /// any other exception of these types for it would restart Kaption over a game that draws perfectly well.
        /// </summary>
        [TestMethod]
        [DataRow(unchecked((int)0x8007000E), typeof(OutOfMemoryException), DisplayName = "out of memory")]
        [DataRow(unchecked((int)0x8876017C), typeof(OutOfMemoryException), DisplayName = "out of graphics memory")]
        [DataRow(unchecked((int)0x88980406), typeof(InvalidOperationException), DisplayName = "any other reason")]
        public void WpfsOwnNoticeOfTheFault_IsRecognised_AndNothingElseOfItsType(int reason, Type type)
        {
            static bool Handled(Exception error) =>
                new DrawingRecovery([], startAgain: (_, _) => true, tellPlayer: _ => { }).Handle(error);
            static Exception Thrown(Action action)
            {
                try { action(); }
                catch (Exception ex) { return ex; }
                throw new AssertFailedException("nothing was thrown");
            }

            Exception windows = Thrown(() => WpfSaysDrawingStopped(reason));
            Assert.IsInstanceOfType(windows, type);
            Assert.IsTrue(Handled(windows));

            Assert.IsFalse(Handled(Thrown(() => NotifySyncChannelMessage(reason))), "a picture drawn off screen: windows still draw");
            Assert.IsFalse(Handled(Thrown(() => throw (Exception)Activator.CreateInstance(type))));
        }

        /// <summary>The real WPF method: a new WPF that renames it fails here, not on a player's PC.</summary>
        private static void WpfSaysDrawingStopped(int reason)
        {
            Type context = typeof(System.Windows.Media.Visual).Assembly.GetType("System.Windows.Media.MediaContext", throwOnError: true);
            context.GetMethod("NotifyPartitionIsZombie", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(
                RuntimeHelpers.GetUninitializedObject(context), BindingFlags.DoNotWrapExceptions, null, [reason], null);
        }

        /// <summary>Named like WPF's caller for off-screen pictures.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void NotifySyncChannelMessage(int reason) => WpfSaysDrawingStopped(reason);
    }
}
