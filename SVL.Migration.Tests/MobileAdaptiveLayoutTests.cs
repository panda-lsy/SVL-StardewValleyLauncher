using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Controls;
using SVL.Avalonia.Services;
using SVL.Avalonia.Views;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class MobileAdaptiveLayoutTests
{
    [TestMethod]
    public void LandscapeSidebar_ShouldFitViewportAndRemainScrollable()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        session.Dispatch(() =>
        {
            var content = new StackPanel();
            for (var i = 0; i < 12; i++) content.Children.Add(new Button { Content = $"操作 {i}", Height = 48 });
            var sidebar = new Border { Child = content };
            sidebar.Classes.Add("mobileScrollableSidebar");
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("280,1,*") };
            grid.Children.Add(sidebar);
            Grid.SetColumn(sidebar, 0);
            var main = new Border();
            Grid.SetColumn(main, 2);
            grid.Children.Add(main);
            MobileAdaptiveGrid.ApplyMobileLayout(grid);
            var scroll = sidebar.Child as ScrollViewer;
            Assert.IsNotNull(scroll);
            Assert.AreSame(content, scroll.Content);
            MobileAdaptiveGrid.ApplyMobileLayout(grid);
            Assert.AreSame(scroll, sidebar.Child, "重复适配不能嵌套滚动容器");

            var viewport = new Border
            {
                Width = 640,
                Height = 320,
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Top,
                Child = grid
            };
            var window = new Window { Content = viewport, Width = 640, Height = 320 };
            try
            {
                window.Show();
                window.UpdateLayout();
                Assert.IsTrue(sidebar.Bounds.Width >= 150 && sidebar.Bounds.Width <= 250);
                Assert.IsTrue(main.Bounds.Width > sidebar.Bounds.Width);
                Assert.IsTrue(scroll.Extent.Height > scroll.Viewport.Height,
                    $"短横屏应能滚动到侧栏底部：extent={scroll.Extent}, viewport={scroll.Viewport}, bounds={scroll.Bounds}, content={content.Bounds}");
                scroll.Offset = new Vector(0, scroll.Extent.Height);
                Assert.IsTrue(scroll.Offset.Y > 0);
            }
            finally { window.Close(); }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [TestMethod]
    public void InstancesPage_ShouldHostTheProvidedPlatformActions()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AvaloniaUiSmokeTests).Assembly);
        session.Dispatch(() =>
        {
            var previous = PlatformInstanceActions.Create;
            try
            {
                var panel = new TextBlock { Text = "平台运行环境" };
                PlatformInstanceActions.Create = () => panel;
                var page = new InstancesPageView();
                var host = page.FindControl<ContentControl>("PlatformInstanceActions");
                Assert.IsNotNull(host);
                Assert.AreSame(panel, host.Content);
                Assert.AreEqual("PathActionsGrid", (host.Parent as Grid)?.Name, "平台检测按钮应位于左侧路径操作中");
                Assert.AreEqual(2, Grid.GetRow(host));
            }
            finally { PlatformInstanceActions.Create = previous; }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
