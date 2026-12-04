using andyScreenSaver;
using andyScreenSaver.windows.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace andyScreenSaverUnitTest
{
    [TestClass]
    public class WpfUiTests
    {
        private sealed class TestPresentationSource : PresentationSource
        {
            public override Visual RootVisual { get; set; }
            public override bool IsDisposed => false;
            protected override CompositionTarget GetCompositionTargetCore() => null;
        }

        private static void RunOnStaThread(Action action)
        {
            Exception captured = null;
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
                finally
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(10)))
            {
                Assert.Fail("STA UI test timed out after 10 seconds.");
            }
            if (captured != null)
            {
                ExceptionDispatchInfo.Capture(captured).Throw();
            }
        }

        private static void PumpDispatcher()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
                null);
            Dispatcher.PushFrame(frame);
        }

        private static KeyEventArgs CreateKeyEvent(Visual rootVisual, Key key)
        {
            var source = new TestPresentationSource { RootVisual = rootVisual };
            return new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
        }

        #region TileGridBuilder WPF Tests

        [TestMethod]
        public void TileGridBuilder_BuildGrid_PopulatesUniformGridWithImagesAndCaptionOverlays()
        {
            RunOnStaThread(() =>
            {
                var grid = new UniformGrid();
                TileGridBuilder.BuildGrid(
                    grid,
                    gridWidth: 3,
                    gridHeight: 2,
                    borderThickness: 4,
                    initialImageProvider: idx => new InitialTileImage(
                        image: null,
                        caption: idx % 2 == 0 ? $"Caption {idx}" : string.Empty,
                        showCaptions: idx % 2 == 0),
                    calcOverlayWidth: () => 400,
                    calcOverlayHeight: () => 300);

                Assert.AreEqual(2, grid.Rows);
                Assert.AreEqual(3, grid.Columns);
                Assert.AreEqual(6, grid.Children.Count);

                // Row-major GetBorderAt verification
                var cell00 = TileGridBuilder.GetBorderAt(grid, 0, 0);
                var cell10 = TileGridBuilder.GetBorderAt(grid, 1, 0);
                var cell21 = TileGridBuilder.GetBorderAt(grid, 2, 1);

                Assert.IsNotNull(cell00);
                Assert.IsNotNull(cell10);
                Assert.IsNotNull(cell21);
                Assert.AreEqual(new Thickness(4), cell00.BorderThickness);

                // Even index (0) has a Grid container with image + CaptionOverlay Border
                Assert.IsInstanceOfType(cell00.Child, typeof(Grid));
                var container = (Grid)cell00.Child;
                Assert.AreEqual(2, container.Children.Count);
                Assert.IsInstanceOfType(container.Children[0], typeof(indexableImage));
                Assert.AreEqual(0, ((indexableImage)container.Children[0]).ImageIndex);
                var overlay = container.Children[1] as Border;
                Assert.IsNotNull(overlay);
                Assert.AreEqual("CaptionOverlay", overlay.Tag);
                Assert.AreEqual("Caption 0", ((TextBlock)overlay.Child).Text);

                // Odd index (1) has a direct indexableImage child with no overlay
                Assert.IsInstanceOfType(cell10.Child, typeof(indexableImage));
                Assert.AreEqual(1, ((indexableImage)cell10.Child).ImageIndex);

                // Cell (2, 1) is index 1*3 + 2 = 5 (odd -> direct indexableImage)
                Assert.IsInstanceOfType(cell21.Child, typeof(indexableImage));
                Assert.AreEqual(5, ((indexableImage)cell21.Child).ImageIndex);

                // SetImageHeights updates direct indexableImage children
                TileGridBuilder.SetImageHeights(grid, 250);
                Assert.AreEqual(250, ((indexableImage)cell10.Child).Height);
                Assert.AreEqual(250, ((indexableImage)cell21.Child).Height);
            });
        }

        #endregion

        #region UiMessageHelper WPF Tests

        [TestMethod]
        public void UiMessageHelper_ShowMessage_UpdatesLabelVisibilityAndTextOnDispatcher()
        {
            RunOnStaThread(() =>
            {
                var label = new Label { Visibility = Visibility.Visible };

                // Empty message while unpaused -> hidden
                UiMessageHelper.ShowMessage(label, isPaused: false, msg: null, showStatsIsSet: false);
                PumpDispatcher();
                Assert.AreEqual(Visibility.Hidden, label.Visibility);

                // Paused with no stats -> "Paused"
                UiMessageHelper.ShowMessage(label, isPaused: true, msg: null, showStatsIsSet: false);
                PumpDispatcher();
                Assert.AreEqual(Visibility.Visible, label.Visibility);
                Assert.AreEqual("Paused", label.Content);

                // Stats enabled while unpaused -> prefixed with "Paused: False\n"
                UiMessageHelper.ShowMessage(label, isPaused: false, msg: "Images: 100", showStatsIsSet: true);
                PumpDispatcher();
                Assert.AreEqual(Visibility.Visible, label.Visibility);
                Assert.AreEqual("Paused: False\nImages: 100", label.Content);

                // Paused + stats enabled -> prefixed with "Paused\n"
                UiMessageHelper.ShowMessage(label, isPaused: true, msg: "Images: 100", showStatsIsSet: true);
                PumpDispatcher();
                Assert.AreEqual(Visibility.Visible, label.Visibility);
                Assert.AreEqual("Paused\nImages: 100", label.Content);

                // Plain non-stats banner (e.g. expiration notice)
                UiMessageHelper.ShowMessage(label, isPaused: false, msg: "Slide show is stopped", showStatsIsSet: false);
                PumpDispatcher();
                Assert.AreEqual(Visibility.Visible, label.Visibility);
                Assert.AreEqual("Slide show is stopped", label.Content);
            });
        }

        #endregion

        #region Window1 WPF Keyboard & Mouse Behavior Tests

        [TestMethod]
        public void Window1_KeyQAndEscape_TriggerImmediateNonBlockingShutdown()
        {
            RunOnStaThread(() =>
            {
                var winQ = new Window1(skipStartupSideEffects: true);
                var qArgs = CreateKeyEvent(winQ, Key.Q);

                var sw = Stopwatch.StartNew();
                winQ.DispatchKeyForTest(qArgs);
                sw.Stop();

                Assert.IsTrue(qArgs.Handled, "Q key should be marked Handled.");
                Assert.IsTrue(winQ.IsShuttingDownForTest, "Q key should initiate shutdown immediately.");
                Assert.IsTrue(sw.ElapsedMilliseconds < 250, $"Q shutdown handler should return immediately, took {sw.ElapsedMilliseconds}ms");

                var winEsc = new Window1(skipStartupSideEffects: true);
                var escArgs = CreateKeyEvent(winEsc, Key.Escape);
                winEsc.DispatchKeyForTest(escArgs);

                Assert.IsTrue(escArgs.Handled, "Escape key should be marked Handled.");
                Assert.IsTrue(winEsc.IsShuttingDownForTest, "Escape key should initiate shutdown immediately.");
            });
        }

        [TestMethod]
        public void Window1_KeyW_TogglesBetweenFullWindowAndWindowedModeWithCursor()
        {
            RunOnStaThread(() =>
            {
                var win = new Window1(skipStartupSideEffects: true);

                // Default XAML starts borderless (full-window)
                Assert.AreEqual(WindowStyle.None, win.WindowStyle);
                Assert.IsTrue(win.IsFullWindowForTest);

                // Press W -> switch to windowed mode with arrow cursor
                win.DispatchKeyForTest(CreateKeyEvent(win, Key.W));
                Assert.AreEqual(WindowStyle.SingleBorderWindow, win.WindowStyle);
                Assert.AreEqual(ResizeMode.CanResizeWithGrip, win.ResizeMode);
                Assert.AreEqual(Cursors.Arrow, win.Cursor);
                Assert.IsFalse(win.IsFullWindowForTest);

                // Press W again -> return to borderless full-window mode with hidden cursor
                win.DispatchKeyForTest(CreateKeyEvent(win, Key.W));
                Assert.AreEqual(WindowStyle.None, win.WindowStyle);
                Assert.AreEqual(ResizeMode.NoResize, win.ResizeMode);
                Assert.AreEqual(Cursors.None, win.Cursor);
                Assert.IsTrue(win.IsFullWindowForTest);
            });
        }

        [TestMethod]
        public void Window1_KeyPAndSpace_TogglePauseState()
        {
            RunOnStaThread(() =>
            {
                var win = new Window1(skipStartupSideEffects: true);
                Assert.IsFalse(win.IsPausedForTest);

                win.DispatchKeyForTest(CreateKeyEvent(win, Key.P));
                Assert.IsTrue(win.IsPausedForTest);

                win.DispatchKeyForTest(CreateKeyEvent(win, Key.Space));
                Assert.IsFalse(win.IsPausedForTest);
            });
        }

        [TestMethod]
        public void Window1_AnyOtherKey_ExitsOnlyInScreensaverMode()
        {
            RunOnStaThread(() =>
            {
                // Regular slideshow mode (screensaver disabled): arbitrary key must NOT exit
                var slideshowWin = new Window1(skipStartupSideEffects: true);
                slideshowWin.DisableScreensaverMode();
                Assert.IsFalse(slideshowWin.IsScreensaverActiveForTest);

                slideshowWin.DispatchKeyForTest(CreateKeyEvent(slideshowWin, Key.A));
                Assert.IsFalse(slideshowWin.IsShuttingDownForTest, "Unbound key should not exit in slideshow mode.");

                // Screensaver mode: arbitrary key MUST exit
                var saverWin = new Window1(skipStartupSideEffects: true);
                Assert.IsTrue(saverWin.IsScreensaverActiveForTest);

                saverWin.DispatchKeyForTest(CreateKeyEvent(saverWin, Key.A));
                Assert.IsTrue(saverWin.IsShuttingDownForTest, "Unbound key should exit in screensaver mode.");
            });
        }

        [TestMethod]
        public void Window1_MouseJiggle_ExitsOnlyInScreensaverMode()
        {
            RunOnStaThread(() =>
            {
                // Regular slideshow mode: excessive mouse jiggle must NOT exit
                var slideshowWin = new Window1(skipStartupSideEffects: true);
                slideshowWin.DisableScreensaverMode();
                for (int i = 0; i < 120; i++)
                {
                    slideshowWin.DispatchMouseMoveForTest();
                }
                Assert.IsFalse(slideshowWin.IsShuttingDownForTest, "Mouse jiggle should not exit when screensaver mode is disabled.");

                // Windowed mode: excessive mouse jiggle must NOT exit
                var windowedWin = new Window1(skipStartupSideEffects: true);
                windowedWin.DispatchKeyForTest(CreateKeyEvent(windowedWin, Key.W));
                for (int i = 0; i < 120; i++)
                {
                    windowedWin.DispatchMouseMoveForTest();
                }
                Assert.IsFalse(windowedWin.IsShuttingDownForTest, "Mouse jiggle should not exit in windowed mode.");

                // True screensaver mode: excessive mouse jiggle MUST exit
                var saverWin = new Window1(skipStartupSideEffects: true);
                for (int i = 0; i < 120; i++)
                {
                    saverWin.DispatchMouseMoveForTest();
                }
                Assert.IsTrue(saverWin.IsShuttingDownForTest, "Excessive mouse jiggle should exit in screensaver mode.");
            });
        }

        #endregion
    }
}
