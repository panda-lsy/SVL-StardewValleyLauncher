#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;
using GenericModConfigMenu.Framework;

namespace SVL.Migration.Tests
{
    [TestClass]
    public sealed class PcTitleMenuInputTests
    {
        [TestMethod]
        public void ConfigMenusReleaseThePadExceptWhileCapturingAKey()
        {
            var input = new PcTitleMenuInput();
            Assert.IsFalse(input.HideKeys(null));
            Assert.IsTrue(input.HideKeys(new ModConfigMenu()));
            var page = new SpecificModConfigMenu();
            Assert.IsTrue(input.HideKeys(page));
            page.SetBinding(true);
            Assert.IsFalse(input.HideKeys(page));
            page.SetBinding(false);
            Assert.IsTrue(input.HideKeys(page));
            Assert.IsFalse(input.HideKeys(new object()));
            Assert.IsTrue(input.HideKeys(new ModConfigMenu()));
            Assert.IsFalse(input.HideKeys(null));
        }
    }
}

// Minimal title menu shapes; no Mod assembly is loaded into the test runner.
namespace GenericModConfigMenu.Framework
{
    internal sealed class ModConfigMenu { }
    internal sealed class SpecificModConfigMenu
    {
        private object? ActiveKeybindOverlay;
        internal void SetBinding(bool enabled) => ActiveKeybindOverlay = enabled ? new object() : null;
    }
}
