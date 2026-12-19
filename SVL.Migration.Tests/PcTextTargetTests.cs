#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Android;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcTextTargetTests
{
    private class Box
    {
        public bool PasswordBox { get; set; }
        public bool Selected { get; set; } = true;
        public string Text { get; set; } = "旧";
        public void RecieveTextInput(char c) { if (Text.Length < 3) Text += c; }
    }
    private sealed class Part(string? text) { public string? message = text; }
    private sealed class Chat : Box
    {
        public List<Part> finalText = [new("")];
        public int Sent;
        public void setText(string value) => finalText = [new(value.Length > 5 ? "" : value)];
        public void RecieveCommandInput(char c) { if (c == '\r') Sent++; }
    }

    private readonly PcTextTarget _target = new(typeof(Box), typeof(Chat));

    [TestMethod]
    public void UsesGameFiltersAndRejectsStaleFocusPasswordsAndConcurrentChanges()
    {
        var box = new Box { PasswordBox = true };
        Assert.IsNull(_target.Read(box));
        box.PasswordBox = false;
        _target.Complete(box, new Box(), "旧", "错");
        _target.Complete(box, box, "已过期", "错");
        Assert.AreEqual("旧", box.Text);
        _target.Complete(box, box, "旧", "星\n露测试");
        Assert.AreEqual("星露测", box.Text);
        Assert.IsFalse(box.Selected);
        Assert.IsNull(_target.Read(box));
    }

    [TestMethod]
    public void ChatRequiresExplicitNonemptyConfirmationAndLeavesExistingSnippetsAlone()
    {
        var box = new Chat();
        Assert.AreEqual("", _target.Read(box));
        _target.Complete(box, box, "", "你好");
        Assert.AreEqual(1, box.Sent);
        Assert.AreEqual("你好", box.finalText.Single().message);
        foreach (string? value in new[] { null, "", "   ", "ab\rc", "too wide" })
        {
            var other = new Chat();
            _target.Complete(other, other, "", value);
            Assert.AreEqual(0, other.Sent);
        }
        foreach (var text in new[] { null, "草稿" })
        {
            var other = new Chat { finalText = [new(text)] };
            Assert.IsNull(_target.Read(other));
            _target.Complete(other, other, "", "错");
            Assert.AreEqual(0, other.Sent);
            Assert.AreEqual(text, other.finalText.Single().message);
        }
    }
}
