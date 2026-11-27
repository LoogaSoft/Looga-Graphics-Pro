using System.IO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace LoogaSoft.VirtualGeometry.Tests
{
    public sealed class VgSafeModeTests
    {
        private string _folder;

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(Path.GetTempPath(), "LoogaVgSafeModeTests");
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
            VgSafeMode.FolderOverride = _folder;
            VgSafeMode.ResetForTests();
        }

        [TearDown]
        public void TearDown()
        {
            VgSafeMode.FolderOverride = null;
            // The next access reads the real files again.
            VgSafeMode.ResetForTests();
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        [Test]
        public void NoMarkerMeansNoSafeMode()
        {
            Assert.That(VgSafeMode.Active, Is.False);
            Assert.That(VgSafeMode.Reason, Is.Null);
        }

        [Test]
        public void MarkerOfAnotherSessionTurnsSafeModeOnUntilTurnedBackOn()
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "StartGuard.txt"), "1 2");
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("safe mode"));
            Assert.That(VgSafeMode.Active, Is.True, "after the crash");
            Assert.That(File.Exists(Path.Combine(_folder, "StartGuard.txt")), Is.False, "marker");
            Assert.That(File.Exists(Path.Combine(_folder, "SafeMode.txt")), Is.True, "safe mode file");

            // A later start keeps safe mode without a new marker.
            VgSafeMode.ResetForTests();
            Assert.That(VgSafeMode.Active, Is.True, "next start");
            VgSafeMode.FrameDrawn();
            Assert.That(File.Exists(Path.Combine(_folder, "StartGuard.txt")), Is.False, "no start window in safe mode");

            VgSafeMode.TurnBackOn();
            Assert.That(VgSafeMode.Active, Is.False, "turned back on");
            VgSafeMode.ResetForTests();
            Assert.That(VgSafeMode.Active, Is.False, "start after turning back on");
        }

        [Test]
        public void MarkerOfThisProcessIsAScriptReload()
        {
            VgSafeMode.FrameDrawn();
            Assert.That(File.Exists(Path.Combine(_folder, "StartGuard.txt")), Is.True, "marker of the start window");
            VgSafeMode.ResetForTests();
            Assert.That(VgSafeMode.Active, Is.False);
        }

        [Test]
        public void CleanQuitEndsTheStartWindow()
        {
            VgSafeMode.FrameDrawn();
            VgSafeMode.CleanQuit();
            Assert.That(File.Exists(Path.Combine(_folder, "StartGuard.txt")), Is.False);
            VgSafeMode.ResetForTests();
            Assert.That(VgSafeMode.Active, Is.False);
        }
    }
}
