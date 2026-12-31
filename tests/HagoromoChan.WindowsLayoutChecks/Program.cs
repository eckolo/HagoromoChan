using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Text;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using HagoromoChan.LayoutChecks;
using HagoromoChan.Testing;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HagoromoChan.Contracts;
using HagoromoChan.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        try
        {
            TestDiagnostic.ConfigureRedirectedConsole();
            return Run();
        }
        catch (Exception ex)
        {
            var cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            // An exception escaping the independent section boundary means
            // continuation is unavailable (initialization, damage or cleanup).
            Console.WriteLine("TEST-FAIL WindowsLayout.RenderedHistory: Layout execution aborted");
            TestDiagnostic.Exception(TestDiagnosticLevel.Critical, "WindowsLayout.RenderedHistory execution", cause,
                syntheticAssertion: cause is LayoutCheckFailure ? cause.Message : null);
            return 1;
        }
    }

    private static void CheckThreadShortcutMouseRelease()
    {
        var panels = typeof(App).Assembly.GetType("HagoromoChan.Desktop.DesktopPanels", true)!;
        var route = panels.GetMethod("TryThreadShortcutMouseRelease", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dispatched = new List<int>();
        bool TryRelease(MouseButton button, ModifierKeys modifiers, bool navigate) =>
            (bool)route.Invoke(null, [button, modifiers, (Func<int, bool>)(direction =>
            {
                dispatched.Add(direction);
                return navigate;
            })])!;
        Require(TryRelease(MouseButton.XButton1, ModifierKeys.None, true) &&
            TryRelease(MouseButton.XButton2, ModifierKeys.None, true) && dispatched.SequenceEqual(new[] { 1, 2 }),
            "The two WPF extended mouse releases must route Back then Forward exactly once.");
        dispatched.Clear();
        Require(!TryRelease(MouseButton.XButton1, ModifierKeys.None, false) && dispatched.Count == 1,
            "A mouse release over an ineligible SSP target must remain unhandled.");
        dispatched.Clear();
        Require(!TryRelease(MouseButton.XButton1, ModifierKeys.Control, true) &&
            !TryRelease(MouseButton.XButton2, ModifierKeys.Alt, true) &&
            !TryRelease(MouseButton.Left, ModifierKeys.None, true) &&
            !TryRelease(MouseButton.Right, ModifierKeys.None, true) &&
            !TryRelease(MouseButton.Middle, ModifierKeys.None, true) && dispatched.Count == 0,
            "Ordinary mouse buttons and modified gestures must not invoke navigation.");
    }

    private static int Run()
    {
        // A real Desktop App schedules OnStartup on the dispatcher. The
        // Loaded retry below pumps that dispatcher; production startup here
        // would open the user's data directory and take its instance lock.
        // Load the same styles without ever constructing a production App.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/HagoromoChan.Desktop;component/DesktopResources.xaml", UriKind.Relative)
        });
        // Each of these fixtures creates its own synthetic inputs. A failed
        // assertion must not hide independent later checks. The full history
        // scenario remains one dependent group and does not resume mid-state.
        var sections = new (string Name, Action Check)[]
        {
            ("LocalMotionResources", CheckLocalMotionResources),
            ("WorkActivityResources", CheckWorkActivityResources),
            ("StandardIdleBlink", CheckStandardIdleBlink),
            ("MotionPreviewCatalog", CheckMotionPreviewCatalog),
            ("PreviewStartsUnrevealed", CheckPreviewStartsUnrevealed),
            ("PreviewPoseAnchors", CheckPreviewPoseAnchors),
            ("ComposerClipboardPaste", CheckComposerClipboardPaste),
            ("ThreadShortcutMouseRelease", CheckThreadShortcutMouseRelease),
            ("ThreadSummaryHeader", CheckThreadSummaryHeader),
            ("ConnectionStatusPresentation", CheckConnectionStatusPresentation),
            ("ConversationPaper", CheckConversationPaper),
            ("HistoryHeaderActions", CheckHistoryHeaderActions),
            ("HistoryBookmarks", CheckHistoryBookmarks),
            ("ConversationPlanPublication", CheckConversationPlanPublication),
            ("AttachmentPreviewPublication", CheckAttachmentPreviewPublication),
            ("HistoryWheelBoundaryAndOverlay", CheckHistoryWheelBoundaryAndOverlay),
            ("HistoryBodyBoundaryWithNeighbors", CheckHistoryBodyBoundaryWithNeighbors),
            ("HistoryNormalBodyNavigation", CheckHistoryNormalBodyNavigation),
            ("HistoryOverlayGeometry", CheckHistoryOverlayGeometry),
            ("HistoryExternalScrollOverlay", CheckHistoryExternalScrollOverlay),
            ("ConversationLayout", CheckConversationLayout)
        };
        int failed = 0;
        foreach (var section in sections)
        {
            var openWindows = app.Windows.Count;
            Console.WriteLine($"RUN section {section.Name}");
            try
            {
                section.Check();
                if (app.Windows.Count != openWindows || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
                    throw new InvalidOperationException("Independent fixture did not restore its WPF window/dispatcher boundary.");
                Console.WriteLine($"PASS section {section.Name}");
            }
            catch (Exception ex) when (CanContinueSection(app, openWindows, ex))
            {
                failed++;
                var cause = UnwrapSectionException(ex);
                TestDiagnostic.Exception(TestDiagnosticLevel.Error, "WindowsLayout.RenderedHistory " + section.Name,
                    cause, syntheticAssertion: cause is LayoutCheckFailure ? cause.Message : null);
                Console.WriteLine($"FAIL section {section.Name}");
            }
        }
        Console.WriteLine($"{sections.Length - failed}/{sections.Length} independent layout sections passed.");
        if (failed == 0) return 0;
        Console.WriteLine($"TEST-FAIL WindowsLayout.RenderedHistory: {failed} independent layout section(s) failed");
        return 1;
    }

    private static Exception UnwrapSectionException(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;

    private static bool CanContinueSection(Application app, int openWindows, Exception ex)
    {
        var cause = UnwrapSectionException(ex);
        return !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished &&
            app.Windows.Count == openWindows && cause is not (OutOfMemoryException or AccessViolationException or StackOverflowException);
    }

    private static void CheckConnectionStatusPresentation()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent, UseLayoutRounding = true,
            ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        void Layout()
        {
            panels.RequestArrange();
            panels.Status.UpdateLayout();
            panels.Status.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        ConnectionStatusPresentation View(RelayStatus? relay, bool failed = false, bool sending = false,
            string? error = null, int unread = 0, string warning = "", bool openInput = false,
            AdditionalConnectionActivity additional = default) =>
            ConnectionStatusPresentation.Create(relay, failed, sending, error, warning, unread, openInput,
                "管理状態: 注意", "管理の固定詳細", true, false, "同期要確認", "同期の固定詳細", additional);
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.X + area.Width / 2 - 66, area.Y + area.Height / 2 - 70, 132, 140));
            panels.Attach();
            panels.SetVisible(panels.Status, true);
            Layout();
            Require(panels.Status.IsVisible, "Status fixture must have the ordinary visible status surface.");
            foreach (var (queued, awaiting, waiting) in new[] { (0, 0, false), (2, 0, true), (0, 3, true), (2, 3, true) })
            {
                var relay = new RelayStatus("hagoromo-mini", true, null, queued, awaiting, null);
                var view = View(relay);
                panels.ApplyConnectionStatus(view, expanded: false, retrying: false);
                Layout();
                Require(!panels.ConnectionText.IsVisible && !panels.QueueText.IsVisible &&
                    panels.ConnectionWaitIcon.IsVisible == waiting && panels.ConnectionIndicator.IsVisible,
                    "Compact status suppresses connection/count text and shows exactly one common wait icon when active.");
                Require(panels.RuntimeSummary.IsVisible && !panels.RuntimeDetail.IsVisible &&
                    panels.CloudStatus.Text == "同期要確認", "Existing runtime and cloud warnings remain accessible.");
                var copy = panels.StatusCopyText;
                Require(copy.Contains($"送信待ち {queued} 件　返信待ち {awaiting} 件") &&
                    copy.Contains("購読有効") && copy.Contains("管理の固定詳細") && copy.Contains("同期の固定詳細"),
                    "Compact copy includes the complete observation, not just visible labels.");
                // Negative control for the old visible-label-based copy.
                panels.QueueText.Text = "故意の別ラベル";
                Require(panels.StatusCopyText == copy, "Mutating a presentation label cannot change the observation's copy.");
                panels.ApplyConnectionStatus(view, expanded: true, retrying: false);
                Layout();
                Require(panels.ConnectionText.IsVisible && panels.QueueText.IsVisible &&
                    panels.QueueText.Text == $"送信待ち：{queued}件{Environment.NewLine}返信待ち：{awaiting}件" &&
                    panels.ConnectionText.Text == "購読：有効" &&
                    panels.RuntimeDetail.IsVisible && !panels.RuntimeSummary.IsVisible &&
                    panels.CloudStatus.Text == "同期の固定詳細" && panels.StatusCopyText == copy,
                    "Expanded state shows the same observation in detail and its full copy stays identical.");
            }
            var active = new RelayStatus("hagoromo-mini", true, null, 2, 3, "配信障害");
            var warning = View(active, error: "配信障害", unread: 4, warning: "添付の確認", openInput: true);
            panels.ApplyConnectionStatus(warning, expanded: false, retrying: false);
            Layout();
            Require(panels.ConnectionWaitIcon.IsVisible && panels.UnreadButton.IsVisible &&
                (string)panels.UnreadButton.Content == "新着 4" && panels.ConnectionErrorText.IsVisible &&
                panels.StatusDetail.IsVisible && panels.RelayRetryButton.IsVisible && panels.RelayRetryButton.IsEnabled &&
                panels.OpenInputButton.IsVisible && panels.RuntimeToggleButton.IsVisible,
                "Active waiting coexists with genuine error, notification, retry and input actions.");
            panels.ApplyConnectionStatus(warning, expanded: false, retrying: true);
            Layout();
            Require(panels.RelayRetryButton.IsVisible && !panels.RelayRetryButton.IsEnabled,
                "The existing in-flight retry disabling remains independent of wait.");
            var failed = View(active, failed: true, error: "疎通失敗", unread: 4);
            panels.ApplyConnectionStatus(failed, expanded: false, retrying: false);
            Layout();
            Require(!panels.ConnectionWaitIcon.IsVisible && !panels.RelayRetryButton.IsVisible &&
                panels.ConnectionErrorText.IsVisible && panels.UnreadButton.IsVisible &&
                panels.ConnectionStatusDescription.Contains("接続できません") &&
                panels.StatusCopyText.Contains("未確認") && !panels.StatusCopyText.Contains("送信待ち 2 件") &&
                !panels.StatusCopyText.Contains("返信待ち 3 件"),
                "A failure while old positive RelayStatus remains in memory withdraws its wait and stale values.");
            panels.ApplyConnectionStatus(failed, expanded: true, retrying: false);
            Layout();
            Require(panels.QueueText.IsVisible && panels.QueueText.Text.Contains("未確認") &&
                !panels.QueueText.Text.Contains("2 件") && !panels.QueueText.Text.Contains("3 件"),
                "Expansion cannot resurrect the stale queue.");
            var recovered = View(active with { QueuedCount = 0, AwaitingReplyCount = 0, LastError = null });
            panels.ApplyConnectionStatus(recovered, expanded: false, retrying: false);
            Layout();
            Require(!panels.ConnectionWaitIcon.IsVisible && !panels.ConnectionErrorText.IsVisible &&
                !panels.UnreadButton.IsVisible && !panels.QueueText.IsVisible &&
                panels.StatusCopyText.Contains("送信待ち 0 件　返信待ち 0 件"),
                "Recovery uses the fresh zero counts and clears no-longer-present warnings.");
            var uncertain = View(null, additional: new(true, 0, 0, 0, 1, 1, 1));
            panels.ApplyConnectionStatus(uncertain, expanded: false, retrying: false);
            Layout();
            Require(!panels.ConnectionWaitIcon.IsVisible && panels.StatusDetail.IsVisible &&
                panels.StatusDetail.Text.Contains("送信：成否不明 1件") &&
                panels.StatusDetail.Text.Contains("関連先：不明 1件") &&
                panels.StatusDetail.Text.Contains("送信：失敗 1件") &&
                !panels.StatusDetail.Text.Contains("確認が必要") && !panels.StatusDetail.Text.Contains("自動確認中") &&
                panels.StatusCopyText.Contains("成否不明 1 件") && panels.StatusCopyText.Contains("送信失敗 1 件"),
                "Unknown results remain short independent state rows, not an active wait or user instruction.");
            // Use the actual narrow surface. The full source explanation is
            // deliberately far wider than the status window and must remain
            // in copy/tooltip without truncating the multiple visible rows.
            // The product mascot is borderless/no-resize. A standard resizable
            // Win32 frame enforces a minimum tracking width (observed 136 DIP);
            // a request for 96 px alone cannot establish a narrow fixture.
            var ownerScale = NativeDesktop.Scale(owner);
            int Px(double dip) => (int)Math.Round(dip * ownerScale);
            void ResizeMascot(double width)
            {
                var rect = new ScreenRect(area.X + area.Width / 2 - Px(width) / 2,
                    area.Bottom - Px(144), Px(width), Px(140));
                owner.Width = rect.Width / ownerScale;
                owner.Height = rect.Height / ownerScale;
                NativeDesktop.SetBounds(owner, rect);
                owner.UpdateLayout();
                owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Require(NativeDesktop.Bounds(owner) == rect,
                    $"The synthetic mascot must realize the requested physical rectangle: {NativeDesktop.Bounds(owner)} != {rect}.");
            }
            bool FitsStatus(FrameworkElement element)
            {
                if (!element.IsVisible || !element.IsArrangeValid || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                    return false;
                var origin = element.TransformToAncestor(panels.Status).Transform(new Point());
                return origin.X >= -1 && origin.Y >= -1 &&
                    origin.X + element.ActualWidth <= panels.Status.ActualWidth + 1 &&
                    origin.Y + element.ActualHeight <= panels.Status.ActualHeight + 1;
            }
            ResizeMascot(224);
            const string longExplanation = "選択中の会話の送信接続と購読状態を確認できません。下書きを保持し、同じ要求の自動再送は行いません。";
            var narrow = ConnectionStatusPresentation.Create(active, false, false, "中継からの長い配信エラー詳細", "", 4,
                true, "管理：注意", "管理の長いパスを含む完全な説明", true, false, "一覧同期中", "一覧取得元の長い詳細",
                new(true, 0, 0, 0, 2, 3, 1),
                [new("送信接続", "未確認", longExplanation), new("添付", "未対応", "添付と本文の下書きは保持します。")],
                "管理：注意", "一覧：同期中", "照合済名の版差：193件");
            panels.ApplyConnectionStatus(narrow, expanded: false, retrying: false);
            Layout();
            var wideWarningHeight = panels.StatusDetail.ActualHeight;
            Require(FitsStatus(panels.StatusDetail), "The wide baseline must show the same five warning rows.");
            ResizeMascot(96);
            Layout();
            var nativeStatus = NativeDesktop.Bounds(panels.Status);
            var nativeMascot = NativeDesktop.Bounds(owner);
            var statusScale = NativeDesktop.Scale(panels.Status);
            Require(panels.Status.IsVisible && nativeStatus.Width == nativeMascot.Width &&
                Math.Abs(panels.Status.ActualWidth - nativeStatus.Width / statusScale) <= 1 &&
                Math.Abs(panels.Status.ActualWidth - 96) <= 1,
                $"Narrow auxiliary must follow actual mascot geometry: native status/mascot={nativeStatus.Width}/{nativeMascot.Width}, DIP={panels.Status.ActualWidth}, scale={statusScale}.");
            Require(
                panels.StatusDetail.Text.Split('\n').Length == 5 &&
                panels.StatusDetail.TextTrimming == TextTrimming.None &&
                panels.StatusDetail.TextWrapping == TextWrapping.Wrap &&
                double.IsPositiveInfinity(panels.StatusDetail.MaxHeight) &&
                panels.StatusDetail.ActualHeight >= panels.StatusDetail.FontSize * 5 - 1 &&
                panels.StatusDetail.ActualHeight > wideWarningHeight && FitsStatus(panels.StatusDetail) &&
                panels.StatusDetail.ActualHeight + 2 >= panels.StatusDetail.DesiredSize.Height &&
                !panels.StatusDetail.Text.Contains(longExplanation) &&
                ((string)panels.StatusDetail.ToolTip).Contains(longExplanation) &&
                panels.StatusCopyText.Contains(longExplanation) &&
                FitsStatus(panels.UnreadButton) && FitsStatus(panels.RelayRetryButton) && FitsStatus(panels.OpenInputButton) &&
                FitsStatus(panels.RuntimeToggleButton),
                $"Narrow compact rows must wrap without the old 48 DIP clipping, and preserve all independent controls/details. width={panels.Status.ActualWidth}, warning={panels.StatusDetail.ActualHeight}/{panels.StatusDetail.DesiredSize.Height}, wide={wideWarningHeight}, content={panels.StatusDetail.ActualWidth}, status height={panels.Status.ActualHeight}, unread/retry/input/toggle={FitsStatus(panels.UnreadButton)}/{FitsStatus(panels.RelayRetryButton)}/{FitsStatus(panels.OpenInputButton)}/{FitsStatus(panels.RuntimeToggleButton)}.");
            panels.ApplyConnectionStatus(narrow, expanded: true, retrying: false);
            Layout();
            Require(panels.QueueText.Text == $"送信待ち：2件{Environment.NewLine}返信待ち：3件" &&
                panels.StatusDetail.Text.Split('\n').Length == 5 &&
                panels.CloudStatus.Text == "照合済名の版差：193件" &&
                ((string)panels.CloudStatus.ToolTip).Contains("一覧取得元の長い詳細") &&
                panels.RuntimeDetail.Text == "管理：注意" &&
                ((string)panels.RuntimeDetail.ToolTip).Contains("完全な説明") &&
                panels.StatusCopyText.Contains("一覧取得元の長い詳細"),
                "Narrow detailed rows remain structured, and complete source details are still available.");
            var fullSync = "Chat／Work\n一覧同期中\n履歴未照合 9 件\n履歴欠損可能性 9 件\n会話名未照合 14 件\n会話名照合済み・取得元版差\n193 件\n発言日時未確認\n190 件";
            var shortSync = "Chat／Work\n一覧：同期中\n履歴未照合：9件\n履歴欠損可能性：9件\n会話名未照合：14件";
            var shortDetail = shortSync + "\n照合済名の版差：193件\n発言日時未確認：190件";
            ConnectionStatusPresentation Example(int reply) => ConnectionStatusPresentation.Create(
                new RelayStatus("hagoromo-mini", true, null, 0, reply, null), false, false, null, "", 0, false,
                "", "管理詳細", false, false, fullSync, fullSync, new(true, 0, 0, 0, 2, 0, 0),
                cloudDisplaySummary: shortSync, cloudDisplayDetails: shortDetail);
            var withReply = Example(1);
            panels.ApplyConnectionStatus(withReply, expanded: true, retrying: false);
            Layout();
            Require(panels.ConnectionWaitIcon.IsVisible && panels.QueueText.Text == $"送信待ち：0件{Environment.NewLine}返信待ち：1件" &&
                panels.StatusDetail.Text == "送信：成否不明 2件" && panels.CloudStatus.Text == shortDetail &&
                panels.CloudStatus.TextWrapping == TextWrapping.Wrap && panels.CloudStatus.TextTrimming == TextTrimming.None &&
                panels.CloudStatus.ActualHeight + 2 >= panels.CloudStatus.DesiredSize.Height && FitsStatus(panels.CloudStatus) &&
                panels.StatusCopyText.Contains("返信待ち 1 件") && panels.StatusCopyText.Contains("193 件") &&
                panels.StatusCopyText.Contains("190 件"),
                "Reported multi-digit status shape remains distinct, readable and fully copied in the narrow window.");
            panels.ApplyConnectionStatus(Example(0), expanded: false, retrying: false);
            Layout();
            Require(!panels.ConnectionWaitIcon.IsVisible && !panels.QueueText.IsVisible &&
                panels.StatusDetail.IsVisible && panels.StatusDetail.Text == "送信：成否不明 2件" &&
                !panels.StatusDetail.Text.Contains("確認が必要") && !panels.StatusDetail.Text.Contains("自動確認中") &&
                panels.StatusCopyText.Contains("自動再送しません") && !panels.StatusCopyText.Contains("確認が必要"),
                "Actual reply wait disappearing only removes the clock; unknown state does not request user action.");
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckThreadSummaryHeader()
    {
        var old = new DateTimeOffset(new DateTime(2025, 12, 31, 23, 45, 6, DateTimeKind.Local));
        var current = new DateTimeOffset(new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Local));
        var cloud = new CloudConversationThread("external", new CloudConversationMetadata(
            new CloudConversationIdentity("chatgpt", "fixture", "external"), "work", "会話名", true, "p", "プロジェクト", current, null, null));
        const string longTitle = "この題名は狭幅で文字を省略して表示します。完全な題名はツールチップで確認できます。";
        var fixtures = new (CloudConversationThread? Cloud, DateTimeOffset? At, string? Expected, double Height)[]
        {
            (null, current, "1/1 00:01　｜　", 48),
            (null, old, "2025/12/31 23:45　｜　", 48),
            (cloud, current, "1/1 00:01　｜　", 64),
            (cloud, old, "2025/12/31 23:45　｜　", 64),
            (cloud, null, null, 64)
        };
        foreach (var (thread, at, expected, height) in fixtures)
        foreach (var width in new[] { 320.0, 245.0 })
        {
            int opened = 0;
            var row = new HistoryRow("thread:fixture", null, "fixture", longTitle, "Latest excerpt")
            {
                CloudThread = thread, LatestMessageAt = at, CloudSortTimeProvisional = at is null
            };
            var frame = (Border)DesktopPanels.BuildThreadSummary(row, () => opened++, 2026);
            // Render the normal template before showing it under the physical
            // pointer: a real hover highlight is intentionally unchanged.
            frame.Measure(new Size(width, height + 24));
            frame.Arrange(new Rect(0, 0, width, height + 24));
            frame.UpdateLayout();
            var normalButton = (ThreadSummaryButton)frame.Child;
            var inner = normalButton.TranslatePoint(new Point(5, normalButton.ActualHeight / 2), frame);
            Require(PaperSampleMatches(frame, inner, 0xFFF7E5),
                "Thread summary interior must transmit the same light as other paper surfaces.");
            // A live WPF presentation source is required for genuine visibility
            // and hit-testing, rather than only detached-element measurement.
            var window = new Window
            {
                Width = width, Height = height + 24, WindowStyle = WindowStyle.None,
                ShowActivated = false, ShowInTaskbar = false, Content = frame
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                var button = (ThreadSummaryButton)frame.Child;
                // Inside the summary action, not merely on the outside ring:
                // its normal background must not paint a second paper layer.
                RequirePaperBrush(frame.Background, 0xFFF7E5, "Thread summary");
                Require(button.Background is SolidColorBrush { Color.A: 0 } &&
                    button.Opacity == 1 && frame.Opacity == 1,
                    "Thread summary action must keep full opacity without adding a second background.");
                Require(ReferenceEquals(button.Style, Application.Current.FindResource(typeof(Button))),
                    "The derived summary control must use the original application Button style.");
                var summary = (DockPanel)button.Content;
                var arrow = (TextBlock)summary.Children[0];
                var content = (StackPanel)summary.Children[1];
                var index = thread is null ? 0 : 1;
                Require(button.Height == height && arrow.Text == "›" && arrow.ActualWidth > 0 &&
                    ((TextBlock)content.Children[index + 1]).Text == "Latest excerpt",
                    "Original summary height, arrow and excerpt remain available in every case.");
                TextBlock title;
                var points = new List<Point>();
                Point Center(FrameworkElement element, double fraction = .5) =>
                    element.TranslatePoint(new Point(element.ActualWidth * fraction, element.ActualHeight / 2), frame);
                if (expected is null)
                {
                    title = (TextBlock)content.Children[index];
                    Require(content.Children.Count == index + 2,
                        "Unknown date must not reserve a date label, separator or gap.");
                }
                else
                {
                    var heading = (DockPanel)content.Children[index];
                    var timestamp = (TextBlock)heading.Children[0];
                    title = (TextBlock)heading.Children[1];
                    var start = timestamp.TranslatePoint(new Point(0, 0), heading);
                    var titleStart = title.TranslatePoint(new Point(0, 0), heading);
                    Require(timestamp.Text == expected && timestamp.ToolTip is string full && full.EndsWith(at!.Value == old ? "23:45:06" : "00:01:00") &&
                        timestamp.ActualWidth > 0 && Math.Abs(start.X) < 1 && titleStart.X >= timestamp.ActualWidth - 1 &&
                        timestamp.ActualWidth + title.ActualWidth <= heading.ActualWidth + 1 &&
                        timestamp.TextWrapping == TextWrapping.NoWrap && timestamp.Cursor == Cursors.Hand && title.ActualWidth > 0,
                        "Original date, separator and tooltip remain on the left; the long title fits only its remaining width.");
                    points.Add(Center(timestamp, .25));
                    points.Add(Center(timestamp, .9)); // date separator / whitespace
                }
                Require(title.Text == longTitle && title.TextTrimming == TextTrimming.CharacterEllipsis &&
                    title.ToolTip is string tooltip && tooltip.StartsWith(longTitle),
                    "The title, arrow and full-title tooltip retain their established action and text.");
                points.Add(Center(title));
                points.Add(Center(arrow));
                points.Add(Center((TextBlock)content.Children[index + 1]));
                if (thread is not null) points.Add(Center((TextBlock)content.Children[0]));
                points.Add(new Point(frame.BorderThickness.Left + 1, frame.ActualHeight / 2)); // frame outside button
                foreach (var point in points)
                {
                    Require(frame.InputHitTest(point) is not null, "The summary surface must receive a genuine WPF hit.");
                    var before = opened;
                    var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                    var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent };
                    button.PreviewPress(down, point, 1, ModifierKeys.None);
                    button.PreviewRelease(up, point, frame.RenderSize, ModifierKeys.None);
                    Require(down.Handled && up.Handled && opened == before + 1,
                        "Every summary surface opens the same preview-route action once without a duplicate inner Button click.");
                    button.BeginPointer(point, 2, ModifierKeys.None);
                    button.FinishPointer(point, frame.RenderSize, ModifierKeys.None);
                    button.BeginPointer(point, 1, ModifierKeys.Control);
                    button.FinishPointer(point, frame.RenderSize, ModifierKeys.Control);
                    button.BeginPointer(point, 1, ModifierKeys.None);
                    button.MovePointer(new Point(point.X + SystemParameters.MinimumHorizontalDragDistance + 1, point.Y), true);
                    button.FinishPointer(point, frame.RenderSize, ModifierKeys.None);
                    Require(opened == before + 1, "Summary trailing click, modifier and drag must not open.");
                }
                var beforeKeyboard = opened;
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Require(opened == beforeKeyboard + 1, "The original keyboard/automation summary action remains callable exactly once.");
            }
            finally { window.Close(); }
        }
    }

    private static HistoryHeaderAction HeaderActionOf(Button button)
    {
        var name = System.Windows.Automation.AutomationProperties.GetName(button);
        return name switch
        {
            "この回答を既読にする" => HistoryHeaderAction.Read,
            "原文を表示" or "書式付きで表示" => HistoryHeaderAction.Format,
            "画像だけ展開する" or "画像だけ閉じる" => HistoryHeaderAction.Images,
            "全文を表示" or "折りたたむ" or "本文と画像を表示" or "本文と画像を折りたたむ" => HistoryHeaderAction.Disclosure,
            "ブックマークに追加" or "ブックマークを解除" or "本文・回答確定未確認のためブックマークできません" or
                "外部ブックマークの上限（10,000件）" => HistoryHeaderAction.Bookmark,
            "この発言の全文をコピー" => HistoryHeaderAction.Copy,
            _ => throw new LayoutCheckFailure("Unknown right header control: " + name)
        };
    }

    private static Button[] RightHeaderButtons(DockPanel header) => header.Children.OfType<Button>()
        .Where(button => DockPanel.GetDock(button) == Dock.Right).ToArray();

    private static Button[] VisibleRightHeaderButtons(DockPanel header) => RightHeaderButtons(header)
        .Where(button => button.Visibility == Visibility.Visible)
        .OrderBy(button => button.TranslatePoint(new Point(), header).X).ToArray();

    private static void RequireHeaderOrder(DockPanel header, HistoryHeaderAction[] all, HistoryHeaderAction[] visible,
        bool live, string context)
    {
        var declarations = RightHeaderButtons(header).Reverse().Select(HeaderActionOf).ToArray();
        var drawn = VisibleRightHeaderButtons(header);
        var actions = drawn.Select(HeaderActionOf).ToArray();
        var details = $"{context}: declared={string.Join(",", declarations)}, drawn={string.Join(",", actions)}, " +
            $"width={header.ActualWidth:F1}, " + string.Join(";", drawn.Select(button =>
                $"{HeaderActionOf(button)}:{button.TranslatePoint(new Point(), header).X:F1}/{button.ActualWidth:F1}"));
        Require(declarations.SequenceEqual(all) && actions.SequenceEqual(visible),
            "Every real header control and visible subset must retain the independent order. " + details);
        double right = 0;
        foreach (var button in drawn)
        {
            var x = button.TranslatePoint(new Point(), header).X;
            Require(button.ActualWidth > 0 && x >= right - 1 && x + button.ActualWidth <= header.ActualWidth + 1 &&
                (!live || button.IsVisible), "Header controls must remain visible, disjoint and inside the header. " + details);
            right = x + button.ActualWidth;
        }
    }

    private static void CheckHistoryHeaderActions()
    {
        // A production card and its actual plan application are used with
        // controlled width/visibility inputs, before and after a real WPF
        // presentation source is attached. The existing conversation tests
        // exercise the corresponding live history and pointer operations.
        var owner = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Height = 480,
            ShowActivated = false, ShowInTaskbar = false
        };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        var build = type.GetMethod("BuildHistoryCard", Flags)!;
        var configure = type.GetMethod("ConfigureHistoryCard", Flags)!;
        var planConstructor = type.GetNestedType("HistoryCardPlan", BindingFlags.NonPublic)!
            .GetConstructors(Flags).Single(ctor => ctor.GetParameters().Length == 12);
        HistoryHeaderAction[] complete =
        [
            HistoryHeaderAction.Read, HistoryHeaderAction.Format, HistoryHeaderAction.Images,
            HistoryHeaderAction.Disclosure, HistoryHeaderAction.Bookmark, HistoryHeaderAction.Copy
        ];
        var read = HistoryHeaderAction.Read;
        var format = HistoryHeaderAction.Format;
        var images = HistoryHeaderAction.Images;
        var fold = HistoryHeaderAction.Disclosure;
        var mark = HistoryHeaderAction.Bookmark;
        var copy = HistoryHeaderAction.Copy;
        var cases = new (string Name, bool Markdown, bool Image, bool ImageSpace, bool Collapsible, bool Collapsed,
            bool Raw, bool Unread, bool Marked, bool Back, bool External, bool Unavailable, HistoryHeaderAction[] Visible)[]
        {
            ("all", true, true, true, true, false, false, true, false, false, false, false, [read,format,images,fold,mark,copy]),
            ("read marked raw detail", true, true, true, true, false, true, false, true, true, false, false, [format,images,fold,mark,copy]),
            ("collapsed with image", true, true, true, true, true, false, true, true, false, false, false, [read,images,fold,mark,copy]),
            ("image cannot fit", true, true, false, true, true, false, false, false, false, false, false, [fold,mark,copy]),
            ("plain short", false, false, false, false, false, false, false, false, false, false, false, [mark,copy]),
            ("plain unread marked", false, false, false, false, false, false, true, true, false, false, false, [read,mark,copy]),
            ("format only", true, false, false, false, false, false, false, false, false, false, false, [format,mark,copy]),
            ("long plain preview", false, false, false, true, true, false, false, false, false, false, false, [fold,mark,copy]),
            ("external cached body", false, false, false, false, false, false, true, true, true, true, false, [read,mark,copy]),
            ("external unavailable body", false, false, false, false, false, false, false, false, false, true, true, [mark])
        };
        var timestamp = DateTimeOffset.UnixEpoch;
        var cloud = new CloudConversationThread("header-cloud", new CloudConversationMetadata(
            new CloudConversationIdentity("chatgpt", "header-fixture", "header-source"), "work", "試験",
            true, "p", "プロジェクト", timestamp, null, null));
        bool negativeChecked = false;
        owner.Show();
        try
        {
            panels.Attach();
            foreach (var fixture in cases)
            foreach (var bodyWidth in new[] { 245d, 340d })
            {
                var threadId = fixture.External ? cloud.ThreadId : "header-thread";
                var source = fixture.Markdown ? "**書式付きの本文**" : "通常の本文";
                if (fixture.Collapsible) source += "\n" + string.Join("\n", Enumerable.Repeat("追加行", 12));
                var message = new ChatMessage(1, "header-" + fixture.Name, "assistant", source, null, timestamp)
                {
                    Thread = new ThreadMembership(threadId, 1), ThreadTitle = "試験",
                    Attachments = fixture.Image ? [new MessageAttachment(Guid.NewGuid(), "header.png", 32, new string('0', 64))] : []
                };
                var row = new HistoryRow(message.Id, message, threadId, "試験", null)
                {
                    CloudThread = fixture.External ? cloud : null,
                    CloudEntry = fixture.External ? new CloudHistoryEntry("header-source-message", "assistant",
                        source, timestamp, timestamp, 1, !fixture.Unavailable, !fixture.Unavailable) : null
                };
                panels.SetBookmarks(fixture.Marked ? [message.Id] : []);
                var card = build.Invoke(panels, [message, bodyWidth, OverlaySide.Right, row, true])!;
                var preview = fixture.Collapsed ? new HistoryExcerpt("折りたたんだ本文", 44) : null;
                var imageSpace = fixture.ImageSpace ? 80d : 0d;
                var plan = planConstructor.Invoke([row, preview, imageSpace, fixture.Collapsed ? 0d : imageSpace,
                    0d, fixture.Collapsible, fixture.Image, fixture.Raw, fixture.Unread, fixture.Marked, fixture.Back, false]);
                configure.Invoke(panels, [card, plan, bodyWidth, OverlaySide.Right]);
                var bubble = (DockPanel)card.GetType().GetProperty("Card")!.GetValue(card)!;
                var metadata = (TextBlock)card.GetType().GetProperty("Metadata")!.GetValue(card)!;
                var heading = (DockPanel)metadata.Parent;
                var header = (DockPanel)heading.Parent;
                var bookmark = (Button)card.GetType().GetProperty("Bookmark")!.GetValue(card)!;
                var back = (Button)card.GetType().GetProperty("Back")!.GetValue(card)!;
                var title = (Button)card.GetType().GetProperty("HeaderAction")!.GetValue(card)!;
                var all = complete.Where(action => action != images || fixture.Image).ToArray();
                var outerWidth = bodyWidth + 2 * (BubbleLayout.TailDepth + BubbleLayout.FramePadding + BubbleLayout.FrameBorder);
                foreach (var dpi in new[] { 1d, 1.5d })
                {
                    bubble.UseLayoutRounding = true;
                    VisualTreeHelper.SetRootDpi(bubble, new DpiScale(dpi, dpi));
                    bubble.Measure(new Size(outerWidth, 440));
                    bubble.Arrange(new Rect(0, 0, outerWidth, 440));
                    bubble.UpdateLayout();
                    RequireHeaderOrder(header, all, fixture.Visible, false, $"{fixture.Name}, width={bodyWidth}, probeDpi={dpi}");
                }
                owner.Width = outerWidth;
                owner.Content = bubble;
                owner.UpdateLayout();
                RequireHeaderOrder(header, all, fixture.Visible, true, $"{fixture.Name}, width={bodyWidth}, liveDpi={VisualTreeHelper.GetDpi(bubble).DpiScaleX}");
                Require(bookmark.Visibility == Visibility.Visible && bookmark.IsEnabled == !fixture.Unavailable &&
                    Equals(bookmark.Content, fixture.Marked ? "★" : "☆") &&
                    (fixture.Unavailable ? bookmark.Opacity < 1 : bookmark.Opacity == 1),
                    "The permanent bookmark control remains present, independently marked and correctly disabled.");
                Require(back.Visibility == (fixture.Back ? Visibility.Visible : Visibility.Collapsed) &&
                    DockPanel.GetDock(back) == Dock.Left && title.IsVisible && title.ActualWidth > 0,
                    "The independent left back action and visible thread title must be retained.");
                if (!negativeChecked)
                {
                    // Recreate the old erroneous physical order in a fixture
                    // only, and make sure the same order oracle rejects it.
                    var formatButton = RightHeaderButtons(header).Single(button => HeaderActionOf(button) == format);
                    var bookmarkIndex = header.Children.IndexOf(bookmark);
                    header.Children.Remove(bookmark);
                    header.Children.Insert(header.Children.IndexOf(formatButton) + 1, bookmark);
                    owner.UpdateLayout();
                    Require(!VisibleRightHeaderButtons(header).Select(HeaderActionOf).SequenceEqual(fixture.Visible),
                        "The previous bookmark-before-format arrangement must fail the WPF coordinate oracle.");
                    header.Children.Remove(bookmark);
                    header.Children.Insert(bookmarkIndex, bookmark);
                    owner.UpdateLayout();
                    RequireHeaderOrder(header, all, fixture.Visible, true, "restored correct order after negative control");
                    negativeChecked = true;
                }
                owner.Content = null;
            }
            Require(negativeChecked, "The real old-order negative control must have been executed.");
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsLoaded) owner.Close();
        }
    }

    private static void CheckHistoryBookmarks()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132, Height = 140,
            ShowActivated = false, ShowInTaskbar = false };
        var read = new HashSet<string>(StringComparer.Ordinal);
        var panels = new DesktopPanels(owner, () => { }, () => { }, ids => read.UnionWith(ids), () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object? Field(string name) => type.GetField(name, Flags)?.GetValue(panels)
            ?? throw new LayoutCheckFailure("Bookmark fixture field missing: " + name);
        object? Invoke(string name, params object[] args) => type.GetMethod(name, Flags)!.Invoke(panels, args);
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            panels.Conversation.UpdateLayout();
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        object Card(string id) => ((System.Collections.IDictionary)Field("_liveHistory")!)[id]
            ?? throw new LayoutCheckFailure("Bookmark fixture card not offered: " + id);
        Button CardButton(string id, string name) => (Button)Card(id).GetType().GetProperty(name)!.GetValue(Card(id))!;
        HistoryIdlePresentation Idle() => (HistoryIdlePresentation)Field("_historyIdle")!;
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var original = new ChatMessage(1, "mark-one", "assistant", "読み返す発言", null, DateTimeOffset.UnixEpoch);
            var later = new ChatMessage(2, "mark-two", "user", "**通常の発言** [fixture link](https://example.invalid/)", null, DateTimeOffset.UnixEpoch.AddSeconds(1));
            panels.UpdateHistory([original, later], [original.Id]);
            panels.ShowMessage(original.Id);
            Layout();
            var mark = CardButton(original.Id, "Bookmark");
            var check = CardButton(original.Id, "Read");
            Require(mark.IsVisible && check.IsVisible && mark.Content.Equals("☆") &&
                !Equals(mark.ToolTip, check.ToolTip),
                "Bookmark and unread are independent visible actions on one real card.");
            var saved = new HashSet<string>(StringComparer.Ordinal);
            var changedMarks = 0;
            panels.BookmarksChanged += ids => { saved = ids; changedMarks++; };
            Click(mark);
            Layout();
            Require(saved.SetEquals([original.Id]) && read.Count == 0 &&
                Equals(CardButton(original.Id, "Bookmark").Content, "★") && CardButton(original.Id, "Read").IsVisible &&
                panels.CombinedUnreadCount == 1, "Clicking the mark cannot consume a read receipt.");

            // Drive the same tracker called by the real preview mouse routes
            // on actual WPF cards. WPF's ClickCount is OS supplied and has no
            // public setter, so supply the OS-equivalent count at that boundary.
            var tracker = (HistoryCardClickTracker)Field("_historyCardClicks")!;
            HistoryCardClickTracker.Target Target(string id) => (HistoryCardClickTracker.Target)
                Card(id).GetType().GetProperty("Gesture")!.GetValue(Card(id))!;
            (object Source, Point Position) Paper(HistoryCardClickTracker.Target target)
            {
                var frame = (Border)target.Bubble.Children[1];
                var position = frame.TranslatePoint(new Point(frame.BorderThickness.Left + 2, frame.ActualHeight / 2),
                    target.Bubble);
                var source = target.Bubble.InputHitTest(position)!;
                Require(HistoryCardClickTracker.Classify(target, source) == HistoryCardClickTracker.Region.BookmarkAndOrdinary,
                    "A real paper padding hit must support the reversible single/double gesture.");
                return (source, position);
            }
            (object Source, Point Position) Metadata(string id, HistoryCardClickTracker.Target target)
            {
                var text = (TextBlock)Card(id).GetType().GetProperty("Metadata")!.GetValue(Card(id))!;
                var position = text.TranslatePoint(new Point(text.ActualWidth / 2, text.ActualHeight / 2), target.Bubble);
                var source = target.Bubble.InputHitTest(position);
                var region = HistoryCardClickTracker.Classify(target, source, position);
                var expected = target.GroupedThread() is null ?
                    HistoryCardClickTracker.Region.BookmarkOnly : HistoryCardClickTracker.Region.BookmarkAndOrdinary;
                var diagnostics = $"id={id}, grouped={target.GroupedThread() ?? "-"}, offered={target.IsOffered()}, " +
                    $"bookmarkable={target.CanBookmark()}, visible={target.Bubble.IsVisible}/{text.IsVisible}, " +
                    $"bubble={target.Bubble.ActualWidth:F1}x{target.Bubble.ActualHeight:F1}, " +
                    $"metadata={text.ActualWidth:F1}x{text.ActualHeight:F1}, point={position}, " +
                    $"hit={source?.GetType().Name ?? "<none>"}, actual={region}, expected={expected}";
                Require(target.IsOffered() && source is not null && region == expected,
                    "The actual offered speaker/time hit must be a bookmark gesture with list navigation only in grouped scope. " + diagnostics);
                return (source!, position);
            }
            bool Press(HistoryCardClickTracker.Target target, (object Source, Point Position) hit, int count,
                ModifierKeys modifiers = ModifierKeys.None)
            {
                var preserve = tracker.ContinuesPending(hit.Source, MouseButton.Left, count, modifiers, _ => hit.Position);
                Invoke("RecordCardPointerInput", false, preserve);
                var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                tracker.PreviewPress(target, e, hit.Source, hit.Position, count, modifiers);
                return e.Handled;
            }
            void Release(HistoryCardClickTracker.Target target, (object Source, Point Position) hit,
                ModifierKeys modifiers = ModifierKeys.None) =>
                tracker.Release(target, hit.Source, hit.Position, modifiers);
            void GestureClick(HistoryCardClickTracker.Target target, (object Source, Point Position) hit, int count,
                ModifierKeys modifiers = ModifierKeys.None)
            {
                Press(target, hit, count, modifiers);
                Release(target, hit, modifiers);
            }
            var originalTarget = Target(original.Id);
            var metaHit = Metadata(original.Id, originalTarget);
            var paperHit = Paper(originalTarget);
            var marksBefore = changedMarks;
            GestureClick(originalTarget, metaHit, 1);
            tracker.FlushSingle();
            Require(changedMarks == marksBefore, "A metadata single click must remain passive.");
            GestureClick(originalTarget, metaHit, 1);
            Require(tracker.ContinuesPending(metaHit.Source, MouseButton.Left, 2, ModifierKeys.None), "First eligible release must survive to the second OS click.");
            GestureClick(originalTarget, metaHit, 2);
            GestureClick(originalTarget, metaHit, 3);
            tracker.FlushSingle();
            Layout();
            Require(changedMarks == marksBefore + 1 && saved.Count == 0 && panels.CombinedUnreadCount == 1 && read.Count == 0,
                "Metadata double click toggles once; triple and timer cannot toggle or consume unread.");
            originalTarget = Target(original.Id);
            paperHit = Paper(originalTarget);
            GestureClick(originalTarget, paperHit, 1);
            GestureClick(originalTarget, paperHit, 2);
            Layout();
            Require(changedMarks == marksBefore + 2 && saved.SetEquals([original.Id]),
                "Paper padding double click invokes the same bookmark toggle.");
            originalTarget = Target(original.Id);
            metaHit = Metadata(original.Id, originalTarget);
            var body = (TextBoxBase)Card(original.Id).GetType().GetProperty("Body")!.GetValue(Card(original.Id))!;
            (object Source, Point Position) BodyHit(TextBoxBase box, HistoryCardClickTracker.Target target, Point local)
            {
                var position = box.TranslatePoint(local, target.Bubble);
                return (target.Bubble.InputHitTest(position)!, position);
            }
            Point CharacterPoint(Rect rect) => new(rect.Left + Math.Max(.5, rect.Width / 2), rect.Top + rect.Height / 2);
            Require(body is TextBox, "Plain-body fixture must exercise the genuine TextBox.");
            var textHit = BodyHit(body, originalTarget, CharacterPoint(((TextBox)body).GetRectFromCharacterIndex(2)));
            Require(HistoryCardClickTracker.Classify(originalTarget, textHit.Source, textHit.Position) ==
                HistoryCardClickTracker.Region.BookmarkText, "A TextBox glyph hit is a bookmark text surface.");
            var buttonHit = ((object)CardButton(original.Id, "Read"), metaHit.Position);
            Require(HistoryCardClickTracker.Classify(originalTarget, body) == HistoryCardClickTracker.Region.BookmarkText &&
                HistoryCardClickTracker.Classify(originalTarget, buttonHit.Item1) == HistoryCardClickTracker.Region.Excluded &&
                HistoryCardClickTracker.Classify(originalTarget, new Hyperlink(new Run("link"))) == HistoryCardClickTracker.Region.Excluded,
                "Body supports the gesture, but controls and hyperlink content never enter its lease.");
            Require(!Press(originalTarget, textHit, 1), "First text press must reach native caret/drag selection.");
            Release(originalTarget, textHit);
            Require(Press(originalTarget, textHit, 2), "Second text press must be handled before native word selection.");
            Release(originalTarget, textHit);
            Require(Press(originalTarget, textHit, 3), "A trailing unmodified text click must not start another selection/toggle.");
            Release(originalTarget, textHit);
            tracker.FlushSingle();
            Layout();
            Require(changedMarks == marksBefore + 3 && saved.Count == 0, "Plain text double click toggles exactly once.");
            originalTarget = Target(original.Id);
            body = (TextBoxBase)Card(original.Id).GetType().GetProperty("Body")!.GetValue(Card(original.Id))!;
            textHit = BodyHit(body, originalTarget, CharacterPoint(((TextBox)body).GetRectFromCharacterIndex(2)));
            GestureClick(originalTarget, textHit, 1);
            GestureClick(originalTarget, textHit, 2);
            Layout();
            Require(changedMarks == marksBefore + 4 && saved.Contains(original.Id), "A new double click toggles back.");
            originalTarget = Target(original.Id);
            metaHit = Metadata(original.Id, originalTarget);
            body = (TextBoxBase)Card(original.Id).GetType().GetProperty("Body")!.GetValue(Card(original.Id))!;
            textHit = BodyHit(body, originalTarget, CharacterPoint(((TextBox)body).GetRectFromCharacterIndex(2)));
            Require(!Press(originalTarget, textHit, 1, ModifierKeys.Control), "Modified first press remains native.");
            Release(originalTarget, textHit, ModifierKeys.Control);
            Require(!Press(originalTarget, textHit, 2, ModifierKeys.Control), "Modified second press remains native.");
            Release(originalTarget, textHit, ModifierKeys.Control);
            Require(!Press(originalTarget, textHit, 1), "Drag start remains native.");
            tracker.Move(originalTarget, new Point(textHit.Position.X + SystemParameters.MinimumHorizontalDragDistance + 1,
                textHit.Position.Y), true);
            Release(originalTarget, textHit);
            Require(!Press(originalTarget, textHit, 2), "No text lease survives a drag.");
            Release(originalTarget, textHit);
            GestureClick(originalTarget, buttonHit, 1);
            GestureClick(originalTarget, buttonHit, 2);
            GestureClick(originalTarget, metaHit, 1, ModifierKeys.Control);
            GestureClick(originalTarget, metaHit, 2, ModifierKeys.Control);
            Press(originalTarget, metaHit, 1);
            tracker.Move(originalTarget, new Point(metaHit.Position.X + SystemParameters.MinimumHorizontalDragDistance + 1,
                metaHit.Position.Y), true);
            Release(originalTarget, metaHit);
            GestureClick(originalTarget, metaHit, 2);
            GestureClick(originalTarget, metaHit, 1);
            Invoke("RecordConversationInput", false); // another explicit operation cancels the lease
            GestureClick(originalTarget, metaHit, 2);
            tracker.FlushSingle();
            Require(changedMarks == marksBefore + 4 && saved.SetEquals([original.Id]) && read.Count == 0,
                "Buttons, modified selection, drag and intervening input cannot dispatch a bookmark toggle.");

            Click(CardButton(original.Id, "Read"));
            panels.UpdateHistory([original, later], []);
            Layout();
            Require(read.SetEquals([original.Id]) && saved.Contains(original.Id) &&
                Equals(CardButton(original.Id, "Bookmark").Content, "★") && panels.CombinedUnreadCount == 0,
                "Explicit read clears its own state without changing the saved mark.");
            panels.SetDraftText("保持する下書き");
            var destination = panels.DraftDestination;
            panels.RevealMessage(later.Id);
            Layout();
            var richTarget = Target(later.Id);
            var rich = (RichTextBox)Card(later.Id).GetType().GetProperty("Body")!.GetValue(Card(later.Id))!;
            var paragraph = rich.Document.Blocks.OfType<Paragraph>().Single();
            var run = paragraph.Inlines.OfType<Bold>().Single().Inlines.OfType<Run>().Single();
            var link = paragraph.Inlines.OfType<Hyperlink>().Single();
            var richHit = BodyHit(rich, richTarget, CharacterPoint(run.ContentStart.GetPositionAtOffset(2)!.GetCharacterRect(LogicalDirection.Forward)));
            var linkRun = link.Inlines.OfType<Run>().Single();
            var linkHit = BodyHit(rich, richTarget, CharacterPoint(linkRun.ContentStart.GetPositionAtOffset(2)!.GetCharacterRect(LogicalDirection.Forward)));
            Require(HistoryCardClickTracker.Classify(richTarget, richHit.Source, richHit.Position) == HistoryCardClickTracker.Region.BookmarkText &&
                HistoryCardClickTracker.Classify(richTarget, linkHit.Source, linkHit.Position) == HistoryCardClickTracker.Region.Excluded,
                "Actual rich text glyph hit supports marking; the real document link hit retains link behavior.");
            var beforeRich = changedMarks;
            Require(!Press(richTarget, richHit, 1), "Rich first press remains native.");
            Release(richTarget, richHit);
            Require(Press(richTarget, richHit, 2), "Rich second press intercepts word selection before the native editor.");
            Release(richTarget, richHit);
            tracker.FlushSingle();
            Layout();
            Require(changedMarks == beforeRich + 1 && saved.Contains(later.Id), "Rich text double click toggles the same ID once.");
            richTarget = Target(later.Id);
            rich = (RichTextBox)Card(later.Id).GetType().GetProperty("Body")!.GetValue(Card(later.Id))!;
            paragraph = rich.Document.Blocks.OfType<Paragraph>().Single();
            run = paragraph.Inlines.OfType<Bold>().Single().Inlines.OfType<Run>().Single();
            linkRun = paragraph.Inlines.OfType<Hyperlink>().Single().Inlines.OfType<Run>().Single();
            richHit = BodyHit(rich, richTarget, CharacterPoint(run.ContentStart.GetPositionAtOffset(2)!.GetCharacterRect(LogicalDirection.Forward)));
            linkHit = BodyHit(rich, richTarget, CharacterPoint(linkRun.ContentStart.GetPositionAtOffset(2)!.GetCharacterRect(LogicalDirection.Forward)));
            Require(!Press(richTarget, linkHit, 1), "Link first press is not intercepted.");
            Release(richTarget, linkHit);
            Require(!Press(richTarget, linkHit, 2), "Link second press is not intercepted.");
            Release(richTarget, linkHit);
            Require(!Press(richTarget, richHit, 1, ModifierKeys.Shift), "Modified rich first press remains native.");
            Release(richTarget, richHit, ModifierKeys.Shift);
            Require(!Press(richTarget, richHit, 2, ModifierKeys.Shift), "Modified rich second press remains native.");
            Release(richTarget, richHit, ModifierKeys.Shift);
            Require(!Press(richTarget, richHit, 1), "Rich drag starts natively.");
            tracker.Move(richTarget, new Point(richHit.Position.X + SystemParameters.MinimumHorizontalDragDistance + 1, richHit.Position.Y), true);
            Release(richTarget, richHit);
            Require(!Press(richTarget, richHit, 2), "Rich drag cancels the lease.");
            Release(richTarget, richHit);
            tracker.FlushSingle();
            Require(changedMarks == beforeRich + 1, "Rich link, modified click and drag cannot toggle.");
            Click(CardButton(later.Id, "Bookmark"));
            Layout();
            Require(saved.SetEquals([original.Id]), "Rich fixture leaves the ordinary bookmark state unchanged.");
            var previousAnchor = Field("_anchorId");
            var nav = (Button)Field("_bookmarkMode")!;
            Require(nav.IsEnabled && nav.IsVisible, "The independent bookmark navigation is available.");
            Click(nav);
            Layout();
            Require((bool)type.GetProperty("BookmarkViewOpen", Flags)!.GetValue(panels)! &&
                ((HistoryRow[])Field("_history")!).Select(row => row.Id).SequenceEqual([original.Id]) &&
                panels.DraftText == "保持する下書き" && panels.DraftDestination == destination,
                "Bookmark view shows the exact saved message and does not switch drafts.");
            Require((bool)type.GetProperty("HasVisibleBookmark", Flags)!.GetValue(panels)!,
                "The offered marked card is a genuinely displayed layout slot.");
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout();
            Require(Idle().Stage == HistoryIdleStage.Normal && panels.HistoryOpen,
                "A displayed bookmark must hold history past its usual expiry.");
            Click(nav);
            Layout();
            Require(!((bool)type.GetProperty("BookmarkViewOpen", Flags)!.GetValue(panels)!) &&
                Equals(Field("_anchorId"), previousAnchor) && panels.DraftText == "保持する下書き" &&
                panels.DraftDestination == destination, "A single return restores the former anchor and draft.");
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout();
            Require(Idle().Stage == HistoryIdleStage.Hidden,
                "A marked message not offered at the ordinary latest anchor must not protect the view.");
            panels.RevealMessage(original.Id);
            Layout();
            Click(CardButton(original.Id, "Bookmark"));
            Layout();
            Require(saved.Count == 0 && panels.CombinedUnreadCount == 0, "Explicit unmark is persistent and does not affect unread.");
            Click(CardButton(original.Id, "Bookmark"));
            Layout();

            // A grouped unread preview has a real ordinary single click that
            // opens the thread. Deferral must preserve it, but a double click
            // on the same paper must not perform that first action.
            var grouped = new ChatMessage(3, "mark-group-old", "assistant", "別スレッドの新着", null,
                DateTimeOffset.UnixEpoch.AddSeconds(2))
            {
                Thread = new ThreadMembership("mark-group", 2), ThreadTitle = "同名",
                Attachments = [new MessageAttachment(Guid.NewGuid(), "fixture.txt", 12, new string('0', 64))]
            };
            var groupLatest = new ChatMessage(4, "mark-group-latest", "user", "次の発言", null,
                DateTimeOffset.UnixEpoch.AddSeconds(3))
            { Thread = new ThreadMembership("mark-group", 3), ThreadTitle = "同名" };
            panels.UpdateHistory([original, later, grouped, groupLatest], [grouped.Id]);
            panels.OpenUnread();
            Layout();
            var groupTarget = Target(grouped.Id);
            var groupPaper = Paper(groupTarget);
            var groupBody = (TextBox)Card(grouped.Id).GetType().GetProperty("Body")!.GetValue(Card(grouped.Id))!;
            var groupText = BodyHit(groupBody, groupTarget, CharacterPoint(groupBody.GetRectFromCharacterIndex(2)));
            var beforeGroup = changedMarks;
            var opened = type.GetField("_openedThread", Flags)!;
            GestureClick(groupTarget, groupText, 1);
            Require(opened.GetValue(panels) is null, "The competing body single must be deferred until OS double-click time.");
            GestureClick(groupTarget, groupText, 2);
            tracker.FlushSingle();
            Layout();
            Require(opened.GetValue(panels) is null && changedMarks == beforeGroup + 1 && saved.Contains(grouped.Id),
                "A body double click on a grouped preview toggles rather than opening the thread.");
            groupTarget = Target(grouped.Id);
            groupPaper = Paper(groupTarget);
            GestureClick(groupTarget, groupPaper, 1);
            tracker.FlushSingle(); // equivalent to OS interval expiry
            Layout();
            Require(Equals(opened.GetValue(panels), "mark-group") && changedMarks == beforeGroup + 1,
                "A paper single click still opens the same unread preview after the interval.");
            Invoke("CloseThread");
            panels.OpenUnread();
            Layout();
            groupTarget = Target(grouped.Id);
            var attachment = ((DockPanel)Card(grouped.Id).GetType().GetProperty("Content")!.GetValue(Card(grouped.Id))!)
                .Children.OfType<StackPanel>().Single().Children.OfType<DockPanel>().Single().Children.OfType<TextBlock>().Single();
            Require(HistoryCardClickTracker.Classify(groupTarget, attachment) == HistoryCardClickTracker.Region.Ordinary,
                "Attachment names remain ordinary, not bookmark double-click surfaces.");
            groupPaper = Paper(groupTarget);
            GestureClick(groupTarget, groupPaper, 1);
            panels.ToggleHistory();
            tracker.FlushSingle();
            Layout();
            Require(opened.GetValue(panels) is null && changedMarks == beforeGroup + 1,
                "Closing history cancels a pending paper single and never reopens a thread.");
            Require(!panels.HistoryOpen && saved.Contains(original.Id), "Manual history close is not overridden by bookmark protection.");
            // Independent expectation matrix: the same real click surface
            // opens the same canonical ID regardless of why a card is shown.
            var one = new ChatMessage(5, "mark-single", "assistant", "単独スレッド", null, DateTimeOffset.UnixEpoch.AddSeconds(4))
            { Thread = new ThreadMembership("mark-single-thread", 1), ThreadTitle = "同名" }; // same name, different ID
            var groupEarlier = new ChatMessage(6, "mark-group-earlier", "user", "前の発言", null,
                DateTimeOffset.UnixEpoch.AddMilliseconds(1500))
            { Thread = new ThreadMembership("mark-group", 1), ThreadTitle = "同名" };
            var all = new[] { original, later, groupEarlier, grouped, groupLatest, one };
            string[] Offered() => ((List<string>)Field("_renderedKeys")!).Where(id => Invoke("IsOfferedHistoryRow", id) is true).ToArray();
            object? EndAnchor() => type.GetField("_detailEndAnchor", Flags)!.GetValue(panels);
            var cases = new (ChatMessage Message, string Thread, bool Marked, bool Unread)[]
            {
                (grouped, "mark-group", false, true),
                (grouped, "mark-group", true, false),
                (grouped, "mark-group", true, true),
                (one, "mark-single-thread", false, false)
            };
            foreach (var fixture in cases)
            foreach (var surface in new[] { "metadata", "title", "header", "paper", "body" })
            {
                panels.SetBookmarks(fixture.Marked ? new[] { fixture.Message.Id } : Array.Empty<string>());
                panels.UpdateHistory(all, fixture.Unread ? new[] { fixture.Message.Id } : Array.Empty<string>());
                panels.RevealMessage(fixture.Message.Id);
                Layout();
                var target = Target(fixture.Message.Id);
                Require(target.GroupedThread() == fixture.Thread, "Fixture must be offered in the actual grouped list and resolve the canonical ID.");
                var heading = target.Header.Children.OfType<DockPanel>().Last();
                var titleRight = target.Title.TranslatePoint(new Point(target.Title.ActualWidth, 0), heading).X;
                var headerBlank = heading.TranslatePoint(new Point((titleRight + heading.ActualWidth) / 2, heading.ActualHeight / 2), target.Bubble);
                if (surface == "header")
                    Require(heading.ActualWidth - titleRight > 1, "The short fixture title must leave an actual noncontrol header gap.");
                (object Source, Point Position) point = surface switch
                {
                    "metadata" => Metadata(fixture.Message.Id, target),
                    "title" => (target.Bubble.InputHitTest(target.Title.TranslatePoint(new Point(target.Title.ActualWidth / 2,
                        target.Title.ActualHeight / 2), target.Bubble))!, target.Title.TranslatePoint(new Point(target.Title.ActualWidth / 2,
                        target.Title.ActualHeight / 2), target.Bubble)),
                    "header" => (target.Bubble.InputHitTest(headerBlank)!, headerBlank),
                    "paper" => Paper(target),
                    _ => BodyHit((TextBoxBase)Card(fixture.Message.Id).GetType().GetProperty("Body")!.GetValue(Card(fixture.Message.Id))!,
                        target, CharacterPoint(((TextBox)Card(fixture.Message.Id).GetType().GetProperty("Body")!.GetValue(Card(fixture.Message.Id))!)
                            .GetRectFromCharacterIndex(1)))
                };
                Require(HistoryCardClickTracker.Classify(target, point.Item1, point.Item2) is
                    HistoryCardClickTracker.Region.BookmarkText or HistoryCardClickTracker.Region.BookmarkAndOrdinary or HistoryCardClickTracker.Region.Ordinary,
                    "Every noncontrol list surface is an ordinary navigation target: " + surface);
                var beforeAnchor = Field("_anchorId");
                GestureClick(target, point, 1, ModifierKeys.Control);
                tracker.FlushSingle();
                Require(opened.GetValue(panels) is null, "Modified click must not change grouped destination.");
                Press(target, point, 1);
                tracker.Move(target, new Point(point.Item2.X + SystemParameters.MinimumHorizontalDragDistance + 1, point.Item2.Y), true);
                Release(target, point);
                tracker.FlushSingle();
                Require(opened.GetValue(panels) is null, "Dragging from a grouped surface must not open.");
                var handled = Press(target, point, 1);
                Release(target, point);
                if (surface == "title") Require(handled, "Title pointer press must share the tracker, not arm the inner Button.");
                tracker.FlushSingle();
                Layout();
                Require(Equals(opened.GetValue(panels), fixture.Thread) &&
                    panels.DraftDestination.ThreadId == fixture.Thread &&
                    !(bool)type.GetProperty("BookmarkViewOpen", Flags)!.GetValue(panels)! &&
                    Equals(EndAnchor(), fixture.Message.Id) && Offered().LastOrDefault() == fixture.Message.Id &&
                    ((HistoryRow[])Field("_history")!).Last().Id == (fixture.Message == one ? one.Id : groupLatest.Id),
                    "Single click must open the canonical thread and clicked bottom row without altering full history order: " + surface);
                Invoke("CloseThread");
                Layout();
                Require(Equals(Field("_anchorId"), beforeAnchor), "Returning must restore the original list position.");
            }

            // Same-title, different-ID prior thread reproduces the reported
            // error. The real Button Click used by keyboard accessibility is
            // a negative control for the old ReturnFromBookmarks path.
            bool FilterOpen() => (bool)type.GetProperty("BookmarkViewOpen", Flags)!.GetValue(panels)!;
            var bookmarkControls = (Button)Field("_bookmarkMode")!;
            panels.SetBookmarks([grouped.Id]);
            panels.UpdateHistory(all, []);
            Invoke("OpenThread", "mark-single-thread", true, null!);
            Layout();
            Click(bookmarkControls);
            Layout();
            Require(FilterOpen() && Offered().Contains(grouped.Id) &&
                Equals(opened.GetValue(panels), "mark-single-thread"), "Bookmark fixture retains a distinct prior thread.");
            Click(CardButton(grouped.Id, "HeaderAction"));
            Layout();
            Require(!FilterOpen() && Equals(opened.GetValue(panels), "mark-group") &&
                panels.DraftDestination.ThreadId == "mark-group" && Equals(EndAnchor(), grouped.Id),
                "Bookmark title activation must open clicked canonical ID, not restore the distinct prior thread.");
            Invoke("CloseThread");
            Layout();

            // Match the actual initial detail projection and subsequent
            // navigation for both list origins, including same-prior-thread.
            panels.CloseComposer();
            panels.RevealMessage(grouped.Id);
            Layout();
            var ordinary = Target(grouped.Id);
            GestureClick(ordinary, Metadata(grouped.Id, ordinary), 1);
            tracker.FlushSingle();
            Layout();
            Require(panels.HistoryOpen && !panels.ComposerOpen && Equals(EndAnchor(), grouped.Id),
                "Ordinary entry first establishes a history-only clicked-end window.");
            var expectedHistoryOnlyWindow = Offered();
            var expectedHistoryOnlyPosition = NativePosition();
            // The Up arrow otherwise opens the composer first (M101), not
            // the preceding history row. Establish the same both-open stage
            // for both entry routes before comparing the actual row movement.
            panels.OpenBoth();
            Layout();
            string[] DetailRows() => ((HistoryRow[])Field("_history")!).Select(row => row.Id).ToArray();
            var expectedDetail = DetailRows();
            var expectedWindow = Offered();
            Require(panels.HistoryOpen && panels.ComposerOpen && Equals(EndAnchor(), grouped.Id) &&
                expectedDetail.SequenceEqual([groupEarlier.Id, grouped.Id, groupLatest.Id]) &&
                expectedWindow.LastOrDefault() == grouped.Id, "Ordinary arrow baseline must begin in the actual clicked-end detail, with both panels open.");
            var next = (RepeatButton)Field("_newer")!;
            var previous = (RepeatButton)Field("_older")!;
            (string? Id, TextBoxBase? Body, double Offset, double Extent, double Viewport) NativePosition()
            {
                var ids = Offered();
                if (ids.Length != 1) return default;
                var card = ((System.Collections.IDictionary)Field("_liveHistory")!)[ids[0]];
                if (card is null || (bool)card.GetType().GetProperty("Collapsed")!.GetValue(card)!)
                    return (ids[0], null, 0, 0, 0);
                var native = (TextBoxBase)card.GetType().GetProperty("Body")!.GetValue(card)!;
                return (ids[0], native, native.VerticalOffset, native.ExtentHeight, native.ViewportHeight);
            }
            bool SamePosition((string? Id, TextBoxBase? Body, double Offset, double Extent, double Viewport) a,
                (string? Id, TextBoxBase? Body, double Offset, double Extent, double Viewport) b) =>
                a.Id == b.Id && Math.Abs(a.Offset - b.Offset) <= 1 && Math.Abs(a.Extent - b.Extent) <= 1 &&
                Math.Abs(a.Viewport - b.Viewport) <= 1;
            string ArrowDiagnostic()
            {
                var native = NativePosition();
                return $"offered=[{string.Join(",", Offered())}], anchor={type.GetField("_anchorId", Flags)!.GetValue(panels) ?? "-"}, detail={EndAnchor() ?? "-"}, " +
                    $"body={native.Id ?? "-"}/{native.Offset:F2}/{native.Extent:F2}/{native.Viewport:F2}, " +
                    $"history={panels.HistoryOpen}, composer={panels.ComposerOpen}, up={previous.IsEnabled}, down={next.IsEnabled}, " +
                    $"gesture={Field("_verticalButtonStageGesture")}";
            }
            var expectedInitialPosition = NativePosition();
            int ScrollButton(RepeatButton button, int direction)
            {
                Require(panels.HistoryOpen && panels.ComposerOpen && DetailRows().SequenceEqual(expectedDetail),
                    "Equivalent entry fixture must retain both panels and the canonical detail. " + ArrowDiagnostic());
                var start = Offered();
                var from = Array.IndexOf(expectedDetail, start.FirstOrDefault());
                var target = from + direction;
                Require(from >= 0 && target >= 0 && target < expectedDetail.Length,
                    "The fixture must have a real preceding or following row. " + ArrowDiagnostic());
                // A real overflowing sole native body owns the arrow until
                // its edge. Validate each bounded body movement before the
                // independent arrow which advances exactly one actual row.
                // Never reuse the same physical press across independent
                // actions: WireVerticalArrow intentionally latches a stage
                // change until its next PreviewMouseLeftButtonDown/Space.
                for (var attempt = 1; attempt <= 32; attempt++)
                {
                    Require(button.IsEnabled, "Real adjacent history remains reachable. " + ArrowDiagnostic());
                    var before = ArrowDiagnostic();
                    var native = NativePosition();
                    var end = EndAnchor();
                    var maximum = native.Extent - native.Viewport;
                    var expectedOffset = double.IsFinite(maximum) && maximum > .01
                        ? Math.Clamp(native.Offset + direction * 48d, 0, maximum) : native.Offset;
                    var movesBody = native.Body is not null && Math.Abs(expectedOffset - native.Offset) > .01;
                    var generation = (long)Field("_verticalButtonStageGesture")!;
                    button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                    Require((long)Field("_verticalButtonStageGesture")! == generation + 1,
                        "Each independent press must advance the actual production gesture generation. " + before);
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                    button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
                    Layout();
                    var after = ArrowDiagnostic();
                    Require(panels.HistoryOpen && panels.ComposerOpen,
                        "An adjacent row or native body scroll must not perform a window-stage change. " + before + " -> " + after);
                    if (movesBody)
                    {
                        var moved = NativePosition();
                        Require(Offered().SequenceEqual(start) && Equals(EndAnchor(), end) &&
                            moved.Id == native.Id && ReferenceEquals(moved.Body, native.Body) &&
                            Math.Abs(moved.Offset - expectedOffset) <= 1 && Math.Abs(moved.Offset - native.Offset) > .01,
                            "The native body must consume its real scroll distance before a row move. " + before + " -> " + after);
                        continue;
                    }
                    var offered = Offered();
                    Require(offered.Length > 0 && offered.First() == expectedDetail[target] && EndAnchor() is null &&
                        offered.SequenceEqual(expectedDetail.Skip(target).Take(offered.Length)),
                        "Independent arrow must advance exactly one actual leading row in the complete detail. " + before + " -> " + after);
                    return attempt;
                }
                throw new LayoutCheckFailure("Native-body edge was not reached within the bounded fixture. " + ArrowDiagnostic());
            }
            var expectedDownPresses = ScrollButton(next, 1);
            var expectedDown = Offered();
            var expectedDownPosition = NativePosition();
            var expectedUpPresses = ScrollButton(previous, -1);
            var expectedUp = Offered();
            var expectedUpPosition = NativePosition();
            Invoke("CloseThread");
            panels.CloseComposer();
            Layout();
            foreach (var prior in new string?[] { null, "mark-single-thread", "mark-group" })
            foreach (var surface in new[] { "title", "metadata", "header", "paper", "body" })
            {
                panels.SetBookmarks([grouped.Id]);
                panels.UpdateHistory(all, []);
                if (prior is not null) Invoke("OpenThread", prior, true, null!);
                Layout();
                Click(bookmarkControls);
                Layout();
                var target = Target(grouped.Id);
                Require(FilterOpen() && target.GroupedThread() == "mark-group" && target.IsOffered(),
                    "Bookmark list must resolve its currently offered canonical row.");
                var heading = target.Header.Children.OfType<DockPanel>().Last();
                var titleRight = target.Title.TranslatePoint(new Point(target.Title.ActualWidth, 0), heading).X;
                var blank = heading.TranslatePoint(new Point((titleRight + heading.ActualWidth) / 2, heading.ActualHeight / 2), target.Bubble);
                var titlePoint = target.Title.TranslatePoint(new Point(target.Title.ActualWidth / 2,
                    target.Title.ActualHeight / 2), target.Bubble);
                if (surface == "header") Require(heading.ActualWidth - titleRight > 1, "Bookmark fixture needs noncontrol header gap.");
                var actualBody = (TextBox)Card(grouped.Id).GetType().GetProperty("Body")!.GetValue(Card(grouped.Id))!;
                (object Source, Point Position) point = surface switch
                {
                    "title" => (target.Bubble.InputHitTest(titlePoint)!, titlePoint),
                    "metadata" => Metadata(grouped.Id, target),
                    "header" => (target.Bubble.InputHitTest(blank)!, blank),
                    "paper" => Paper(target),
                    _ => BodyHit(actualBody, target, CharacterPoint(actualBody.GetRectFromCharacterIndex(1)))
                };
                Require(HistoryCardClickTracker.Classify(target, CardButton(grouped.Id, "Bookmark")) ==
                    HistoryCardClickTracker.Region.Excluded, "Explicit bookmark button keeps its own hit target.");
                GestureClick(target, point, 1, ModifierKeys.Control);
                tracker.FlushSingle();
                Press(target, point, 1);
                tracker.Move(target, new Point(point.Position.X + SystemParameters.MinimumHorizontalDragDistance + 1, point.Position.Y), true);
                Release(target, point);
                tracker.FlushSingle();
                Require(FilterOpen() && Equals(opened.GetValue(panels), prior),
                    "Modified clicks and drag must not open from bookmarks.");
                var handled = Press(target, point, 1);
                Release(target, point);
                if (surface == "title") Require(handled, "Bookmark title uses the same single/double lease as the ordinary list.");
                tracker.FlushSingle();
                Layout();
                Require(!FilterOpen() && Equals(opened.GetValue(panels), "mark-group") &&
                    panels.DraftDestination.ThreadId == "mark-group" && Equals(EndAnchor(), grouped.Id) &&
                    panels.HistoryOpen && !panels.ComposerOpen && DetailRows().SequenceEqual(expectedDetail) &&
                    Offered().LastOrDefault() == grouped.Id && Offered().SequenceEqual(expectedHistoryOnlyWindow) &&
                    SamePosition(NativePosition(), expectedHistoryOnlyPosition),
                    "Bookmark entry must open the same actual history-only clicked-end detail before arrow testing: " + prior + "/" + surface +
                    ": " + ArrowDiagnostic());
                panels.OpenBoth();
                Layout();
                Require(panels.HistoryOpen && panels.ComposerOpen && Equals(EndAnchor(), grouped.Id) &&
                    Offered().SequenceEqual(expectedWindow) && SamePosition(NativePosition(), expectedInitialPosition),
                    "Bookmark and ordinary entry must produce the same offered window and native body position in the both-open stage: " +
                    prior + "/" + surface + ": " + ArrowDiagnostic());
                var downPresses = ScrollButton(next, 1);
                Require(downPresses == expectedDownPresses && Offered().SequenceEqual(expectedDown) && EndAnchor() is null &&
                    SamePosition(NativePosition(), expectedDownPosition),
                    "Down uses the same independently verified body/row movement regardless of entry origin. " + ArrowDiagnostic());
                var upPresses = ScrollButton(previous, -1);
                Require(upPresses == expectedUpPresses && Offered().SequenceEqual(expectedUp) && EndAnchor() is null &&
                    SamePosition(NativePosition(), expectedUpPosition),
                    "Up uses the same independently verified ordinary navigation. " + ArrowDiagnostic());
                Invoke("CloseThread");
                panels.CloseComposer();
                Layout();
            }
            panels.SetBookmarks([grouped.Id]);
            Invoke("OpenThread", "mark-single-thread", true, null!);
            Layout();
            var beforeBookmark = Offered();
            Click(bookmarkControls);
            Layout();
            Click(bookmarkControls);
            Layout();
            Require(!FilterOpen() && Equals(opened.GetValue(panels), "mark-single-thread") &&
                Offered().SequenceEqual(beforeBookmark), "Explicit bookmark return remains distinct from title activation.");
            Invoke("CloseThread");
            Layout();

            // Initial clicked-end positioning remains separate from subsequent
            // ordinary navigation. The actual offered first row is the common
            // progression origin, regardless of which entry opened the detail.
            panels.SetBookmarks([grouped.Id]);
            panels.UpdateHistory(all, []);
            panels.RevealMessage(grouped.Id);
            Layout();
            var at = Target(grouped.Id);
            GestureClick(at, Metadata(grouped.Id, at), 1);
            tracker.FlushSingle();
            Layout();
            panels.OpenBoth();
            Layout();
            var canonicalDetail = new[] { groupEarlier.Id, grouped.Id, groupLatest.Id };
            Require(Offered().LastOrDefault() == grouped.Id &&
                ((HistoryRow[])Field("_history")!).Select(row => row.Id).SequenceEqual(canonicalDetail),
                "The old clicked end retains both canonical neighbors.");
            panels.SetDraftText("詳細位置を移動しても保持する下書き");
            var savedDestination = panels.DraftDestination;
            var nextButton = (RepeatButton)Field("_newer")!;
            var previousButton = (RepeatButton)Field("_older")!;
            var bookmarkNav = (Button)Field("_bookmarkMode")!;
            var initialOffered = Offered();
            Click(bookmarkNav);
            Layout();
            Click(bookmarkNav);
            Layout();
            Require(Equals(EndAnchor(), grouped.Id) && Offered().SequenceEqual(initialOffered),
                "Independent bookmark filter return restores initial clicked detail view before navigation.");
            int LeadingIndex() => Array.IndexOf(canonicalDetail, Offered().FirstOrDefault());
            int initialLeading = LeadingIndex();
            Require(initialLeading >= 0 && initialLeading < canonicalDetail.Length - 1 && nextButton.IsEnabled,
                "A later real message must be reachable from the actual leading row.");
            for (var i = initialLeading; i < canonicalDetail.Length - 1; i++)
            {
                nextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, nextButton));
                Layout();
                Require(panels.HistoryOpen && LeadingIndex() == i + 1 && EndAnchor() is null &&
                    Offered().All(id => canonicalDetail.Contains(id)),
                    "Down advances precisely one leading row without retaining a route-dependent end cursor.");
            }
            Require(Offered().SequenceEqual([groupLatest.Id]),
                "Repeated Down reaches the actual latest single row before closing.");
            for (var i = canonicalDetail.Length - 1; i > 0; i--)
            {
                var beforeUp = ArrowDiagnostic();
                previousButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, previousButton));
                Layout();
                Require(panels.HistoryOpen && LeadingIndex() == i - 1 && EndAnchor() is null,
                    "Up reaches each preceding real row using the same visible origin. " + beforeUp + " -> " + ArrowDiagnostic());
            }
            Require(Offered().FirstOrDefault() == groupEarlier.Id &&
                panels.DraftDestination == savedDestination && panels.DraftText == "詳細位置を移動しても保持する下書き",
                "The earliest row is reachable without changing draft identity or content.");
            var scrolledOffered = Offered();
            Click(bookmarkNav);
            Layout();
            Click(bookmarkNav);
            Layout();
            Require(EndAnchor() is null && Offered().SequenceEqual(scrolledOffered),
                "Independent bookmark filter return restores the scrolled detail view.");
            panels.SelectLatest();
            Layout();
            Require(EndAnchor() is null && Offered().LastOrDefault() == groupLatest.Id,
                "Explicit latest uses the existing latest behavior, not the clicked end.");
            Invoke("CloseThread");
            Layout();

            // Equivalent visible history, independent of entry route. Exercise
            // the actual grouped-card tracker and the same owned wheel / arrow
            // routes used by physical input. Report every outcome before the
            // aggregate assertion so the unchanged product can establish cause.
            const string terminalThread = "visible-terminal-thread";
            var terminalRows = Enumerable.Range(1, 3).Select(i =>
                new ChatMessage(400 + i, $"visible-terminal-{i}", "assistant", $"短文 {i}", null,
                    DateTimeOffset.UnixEpoch.AddSeconds(400 + i))
                { Thread = new ThreadMembership(terminalThread, i), ThreadTitle = "末端" }).ToArray();
            var terminalIds = terminalRows.Select(row => row.Id).ToArray();
            var terminalLatest = terminalRows[^1];
            var terminalFailures = new List<string>();
            long terminalClock = 100000;
            long terminalGesture = 1000;
            var terminalCases = new (string Name, bool Specified, bool Marked, bool Unread)[]
            {
                ("summary", false, false, false),
                ("unread", true, false, true),
                ("bookmark", true, true, false),
                ("both", true, true, true)
            };
            foreach (var fixture in terminalCases)
            foreach (var input in new[] { "wheel", "arrow" })
            {
                Invoke("CloseThread");
                panels.CloseComposer();
                panels.SetBookmarks(fixture.Marked ? new[] { terminalLatest.Id } : Array.Empty<string>());
                panels.UpdateHistory(terminalRows, fixture.Unread ? new[] { terminalLatest.Id } : Array.Empty<string>());
                if (fixture.Specified)
                {
                    panels.RevealMessage(terminalLatest.Id);
                    Layout();
                    var target = Target(terminalLatest.Id);
                    Require(target.IsOffered() && target.GroupedThread() == terminalThread,
                        "Terminal fixture requires a real grouped individual preview: " + fixture.Name);
                    GestureClick(target, Metadata(terminalLatest.Id, target), 1);
                    tracker.FlushSingle();
                }
                else Invoke("OpenThread", terminalThread, true, null!);
                Layout();
                panels.CloseComposer();
                Layout();
                panels.ResetWheelJourney();
                var beforeIds = Offered();
                var mode = EndAnchor();
                var precondition = panels.HistoryOpen && !panels.ComposerOpen &&
                    Equals(opened.GetValue(panels), terminalThread) &&
                    panels.DraftDestination.ThreadId == terminalThread &&
                    beforeIds.SequenceEqual(terminalIds) &&
                    ((HistoryRow[])Field("_history")!).Select(row => row.Id).SequenceEqual(terminalIds) &&
                    (fixture.Specified ? Equals(mode, terminalLatest.Id) : mode is null);
                Console.WriteLine($"INFORMATION history terminal route={fixture.Name}, input={input}, " +
                    $"before=[{string.Join(",", beforeIds)}], detail={mode ?? "-"}, valid={precondition}");
                if (!precondition)
                {
                    terminalFailures.Add(fixture.Name + "/" + input + ": fixture does not have the same three offered rows");
                    continue;
                }
                for (var step = 1; step <= terminalIds.Length; step++)
                {
                    var previousOffered = Offered();
                    var inspected = Invoke("InspectVertical", 1, input == "wheel");
                    if (input == "wheel")
                        panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, -120,
                            new(terminalClock += 1000, ++terminalGesture));
                    else if (nextButton.IsEnabled)
                    {
                        nextButton.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                            { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                        nextButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, nextButton));
                    }
                    Layout();
                    var actual = Offered();
                    var expected = terminalIds.Skip(step).ToArray();
                    var expectedHistory = expected.Length != 0;
                    var passed = panels.HistoryOpen == expectedHistory &&
                        panels.ComposerOpen == !expectedHistory &&
                        actual.SequenceEqual(expected) &&
                        panels.DraftDestination.ThreadId == terminalThread;
                    Console.WriteLine($"INFORMATION history terminal route={fixture.Name}, input={input}, step={step}, " +
                        $"inspected={inspected}, before=[{string.Join(",", previousOffered)}], after=[{string.Join(",", actual)}], " +
                        $"expected=[{string.Join(",", expected)}], history={panels.HistoryOpen}, composer={panels.ComposerOpen}, passed={passed}");
                    if (!passed)
                        terminalFailures.Add($"{fixture.Name}/{input}/{step}: expected {string.Join(",", expected)}, actual {string.Join(",", actual)}, inspected={inspected}");
                    if (!panels.HistoryOpen) break;
                }
                Invoke("CloseThread");
                panels.CloseComposer();
                Layout();
            }
            Require(terminalFailures.Count == 0,
                "Equivalent actual visible history must shrink one card per Down before a window change: " +
                string.Join("; ", terminalFailures));

            // An old long message is offered, with its text scroll preserved.
            var longGroup = grouped with { Text = string.Join("\n", Enumerable.Repeat("長い履歴の本文が続きます。", 100)) };
            panels.SetBookmarks([longGroup.Id]);
            // Observe the original failing setup without manufacturing an
            // input to a possibly hidden candidate. Geometry varies by the
            // monitor, so this is a diagnostic, not a relaxed assertion.
            panels.UpdateHistory([original, later, groupEarlier, longGroup, groupLatest, one], []);
            panels.RevealMessage(longGroup.Id);
            Layout();
            var priorCandidate = ((System.Collections.IDictionary)Field("_liveHistory")!)[longGroup.Id];
            if (priorCandidate is not null)
            {
                var priorTarget = (HistoryCardClickTracker.Target)priorCandidate.GetType().GetProperty("Gesture")!.GetValue(priorCandidate)!;
                var priorMetadata = (TextBlock)priorCandidate.GetType().GetProperty("Metadata")!.GetValue(priorCandidate)!;
                var priorPoint = priorMetadata.TranslatePoint(new Point(priorMetadata.ActualWidth / 2,
                    priorMetadata.ActualHeight / 2), priorTarget.Bubble);
                var priorHit = priorTarget.Bubble.InputHitTest(priorPoint);
                Console.WriteLine($"INFORMATION long preview with unrelated newer list row: " +
                    $"offered={priorTarget.IsOffered()}, visible={priorTarget.Bubble.IsVisible}/{priorMetadata.IsVisible}, " +
                    $"bubble={priorTarget.Bubble.ActualWidth:F1}x{priorTarget.Bubble.ActualHeight:F1}, " +
                    $"metadata={priorMetadata.ActualWidth:F1}x{priorMetadata.ActualHeight:F1}, " +
                    $"hit={priorHit?.GetType().Name ?? "<none>"}, " +
                    $"region={HistoryCardClickTracker.Classify(priorTarget, priorHit, priorPoint)}, actualRows={string.Join(",", Offered())}");
            }
            else Console.WriteLine("INFORMATION long preview with unrelated newer list row: target not in retained candidate set.");
            // Make the long-card scenario a separate offered list endpoint.
            // The later *thread message* remains in the canonical detail,
            // while an unrelated newer list row from the preceding matrix
            // must not win the bottom-priority allocator over this long card.
            panels.UpdateHistory([original, later, groupEarlier, longGroup, groupLatest], []);
            panels.SelectLatest();
            Layout();
            Require(((HistoryRow[])Field("_history")!).Last().Id == longGroup.Id &&
                Offered().LastOrDefault() == longGroup.Id,
                "The long preview fixture must start at the genuinely offered latest list row, not a hidden layout candidate.");
            var longTarget = Target(longGroup.Id);
            var longMeta = Metadata(longGroup.Id, longTarget);
            // A retained visual that is no longer offered cannot acquire a
            // lease or open/toggle, even if its old hit geometry is replayed.
            panels.ToggleHistory();
            Layout();
            Require(!longTarget.IsOffered(), "Closing history must retire the old preview's gesture lease.");
            var marksBeforeRetired = changedMarks;
            GestureClick(longTarget, longMeta, 1);
            GestureClick(longTarget, longMeta, 2);
            tracker.FlushSingle();
            Require(opened.GetValue(panels) is null && changedMarks == marksBeforeRetired,
                "An unoffered history candidate cannot dispatch navigation or bookmark toggling.");
            panels.ToggleHistory();
            panels.SelectLatest();
            Layout();
            longTarget = Target(longGroup.Id);
            GestureClick(longTarget, Metadata(longGroup.Id, longTarget), 1);
            tracker.FlushSingle();
            Layout();
            var longBody = (TextBoxBase)Card(longGroup.Id).GetType().GetProperty("Body")!.GetValue(Card(longGroup.Id))!;
            Require(Offered().LastOrDefault() == longGroup.Id && longBody.ExtentHeight > longBody.ViewportHeight &&
                longBody.VerticalOffset <= .01, "Old long clicked body is offered and scrollable from its beginning.");
            Invoke("MoveHistory", 1);
            Layout();
            Require(Equals(EndAnchor(), longGroup.Id) && longBody.VerticalOffset > .01,
                "Body scrolling stays ahead of ordinary next-message movement.");
            longBody.ScrollToEnd();
            Layout();
            Invoke("MoveHistory", 1);
            Layout();
            Require(Offered().LastOrDefault() == groupLatest.Id, "After the body reaches its end, next reaches the later message.");
            Invoke("CloseThread");
            Layout();
            // Holding a first click while membership changes cannot send it to
            // either the retired source or the newly assigned destination.
            panels.SetBookmarks([grouped.Id]);
            panels.UpdateHistory(all, []);
            panels.RevealMessage(grouped.Id);
            Layout();
            var movedTarget = Target(grouped.Id);
            GestureClick(movedTarget, Metadata(grouped.Id, movedTarget), 1);
            panels.UpdateHistory([original, later, groupEarlier, grouped with { Thread = new ThreadMembership("mark-single-thread", 2) }, groupLatest, one], []);
            tracker.FlushSingle();
            Layout();
            Require(opened.GetValue(panels) is null, "A delayed click cannot navigate after membership changes.");

            // Cached-only cloud mark is an exact display row, not a contiguous
            // paging window. Opening the row must use the normal authorized
            // detail request with a null latest cursor.
            const string cloudId = "mark-cloud-thread";
            const string remoteMark = "cloud_mark_cached_only";
            var cloud = new CloudConversationThread(cloudId, new CloudConversationMetadata(
                new CloudConversationIdentity("chatgpt", "mark-owner", "remote-conversation"), "work", "試験スレッド", true,
                "fixture-project", "試験プロジェクト", DateTimeOffset.UnixEpoch.AddMinutes(1), null, null));
            var cached = new CloudCachedMessage(remoteMark, cloudId, new("remote-mark", "assistant", "保存した本文",
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, true, true));
            panels.SetBookmarks([remoteMark]);
            var requests = new List<(string Thread, string? Before)>();
            panels.CloudHistoryRequested += (thread, before, _) => requests.Add((thread, before));
            panels.UpdateCloudHistoryWithBookmarks(1, "chatgpt", "mark-owner", [cloud], [], [], [], [], [cached], []);
            Invoke("OpenThread", "mark-single-thread", true, null!);
            Layout();
            Click((Button)Field("_bookmarkMode")!);
            Layout();
            var cachedTarget = Target(remoteMark);
            Require(FilterOpen() && cachedTarget.GroupedThread() == cloudId &&
                Equals(opened.GetValue(panels), "mark-single-thread"),
                "Authorized cache-only mark must be offered in bookmarks with a distinct prior thread.");
            var subtitle = (TextBlock)Card(remoteMark).GetType().GetProperty("CloudSubtitle")!.GetValue(Card(remoteMark))!;
            var subPoint = subtitle.TranslatePoint(new Point(subtitle.ActualWidth / 2, subtitle.ActualHeight / 2), cachedTarget.Bubble);
            GestureClick(cachedTarget, (cachedTarget.Bubble.InputHitTest(subPoint)!, subPoint), 1);
            tracker.FlushSingle();
            Layout();
            Require(Equals(opened.GetValue(panels), cloudId) && panels.DraftDestination.ThreadId == cloudId &&
                requests.SequenceEqual(new[] { (cloudId, (string?)null) }) &&
                !((HistoryRow[])Field("_history")!).Any(row => row.Id == remoteMark) && EndAnchor() is null,
                "Cache-only target uses the same authorized normal latest path, without waiting or taking a synthetic cursor.");
            var remoteLatest = new CloudCachedMessage("cloud_mark_latest", cloudId, new("remote-latest", "user",
                "後続の普通の履歴", DateTimeOffset.UnixEpoch.AddMinutes(1), DateTimeOffset.UnixEpoch.AddMinutes(1), 2, true, false));
            panels.UpdateCloudHistoryWithBookmarks(1, "chatgpt", "mark-owner", [cloud], [cached, remoteLatest],
                [new CloudThreadHistoryState(cloudId, false, false, null)], [], [], [cached], []);
            Layout();
            Require(EndAnchor() is null && Offered().LastOrDefault() == remoteLatest.MessageId &&
                requests.SequenceEqual(new[] { (cloudId, (string?)null) }),
                "Later arrival of the original cached target cannot jump to it or initiate special paging.");
            Invoke("CloseThread");
            Layout();
            panels.RevealMessage(remoteMark);
            Layout();
            cachedTarget = Target(remoteMark);
            subtitle = (TextBlock)Card(remoteMark).GetType().GetProperty("CloudSubtitle")!.GetValue(Card(remoteMark))!;
            subPoint = subtitle.TranslatePoint(new Point(subtitle.ActualWidth / 2, subtitle.ActualHeight / 2), cachedTarget.Bubble);
            GestureClick(cachedTarget, (cachedTarget.Bubble.InputHitTest(subPoint)!, subPoint), 1);
            tracker.FlushSingle();
            Layout();
            Require(Equals(EndAnchor(), remoteMark) && Offered().LastOrDefault() == remoteMark &&
                panels.DraftDestination.ThreadId == cloudId, "The same click anchors a now-obtained canonical cloud message.");
            panels.UpdateCloudHistoryWithBookmarks(2, "chatgpt", "other-owner", [], [], [], [], [], [], []);
            Layout();
            Require(EndAnchor() is null && !Offered().Contains(remoteMark) && !Offered().Contains(remoteLatest.MessageId),
                "Scope loss removes the old view cursor and cached body without returning to an unauthorized thread.");

        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    // Sample the actual arranged WPF visual, first with an alpha channel and then
    // composited over two contrasting surfaces. Test the padding/body surfaces
    // rather than treating a brush property's existence as a rendering result.
    private static bool PaperSampleMatches(FrameworkElement surface, Point sample, uint rgb,
        byte alpha = 230, FrameworkElement? captureRoot = null)
    {
        if (captureRoot is null) return StandalonePaperSampleMatches(surface, sample, rgb, alpha);
        // A placed child visual retains its own transform/offset even when
        // RenderTargetBitmap renders it directly; its RenderSize is local,
        // not a native target's full client size. Use the actual WPF
        // presentation root instead of cropping the bottom-aligned content.
        captureRoot.UpdateLayout();
        var presentation = PresentationSource.FromVisual(surface);
        if (presentation?.RootVisual is not Window root ||
            !ReferenceEquals(presentation, PresentationSource.FromVisual(captureRoot)) ||
            !(ReferenceEquals(surface, captureRoot) || captureRoot.IsAncestorOf(surface)))
        {
            Console.WriteLine($"INFORMATION paper sample has no matching native presentation root: {surface.GetType().Name} content={captureRoot.GetType().Name}");
            return false;
        }
        root.UpdateLayout();
        var rootOffset = VisualTreeHelper.GetOffset(root);
        var rootTransform = VisualTreeHelper.GetTransform(root);
        if (!root.IsVisible || VisualTreeHelper.GetParent(root) is not null ||
            rootOffset != new Vector() || rootTransform?.Value.IsIdentity == false)
        {
            Console.WriteLine($"INFORMATION paper presentation root has an unexpected parent/transform: {root.GetType().Name} offset={rootOffset} transform={rootTransform?.Value}");
            return false;
        }
        var position = surface.TranslatePoint(sample, root);
        var dpi = VisualTreeHelper.GetDpi(root);
        // The borderless transparent HWND's actual client pixel grid is the
        // capture extent, not the desired/arranged size of its content.
        var (w, h) = NativeDesktop.ClientSize(root);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || w <= 0 || h <= 0 ||
            position.X < 0 || position.Y < 0 ||
            position.X >= root.RenderSize.Width || position.Y >= root.RenderSize.Height ||
            position.X * dpi.DpiScaleX >= w || position.Y * dpi.DpiScaleY >= h)
        {
            Console.WriteLine($"INFORMATION paper sample outside presentation root: {surface.GetType().Name} local={sample} translated={position} root={root.RenderSize} client={w}x{h} surface={surface.RenderSize}");
            return false;
        }
        int x = (int)Math.Floor(position.X * dpi.DpiScaleX), y = (int)Math.Floor(position.Y * dpi.DpiScaleY);
        // Check the sampled physical pixel's center in the same root space,
        // not just the pre-quantized local point.
        var pixelCenter = new Point((x + .5) / dpi.DpiScaleX, (y + .5) / dpi.DpiScaleY);
        var hit = VisualTreeHelper.HitTest(root, pixelCenter)?.VisualHit;
        bool onSurface = false;
        for (DependencyObject? visual = hit; visual is not null; visual = VisualTreeHelper.GetParent(visual))
            if (ReferenceEquals(surface, visual)) { onSurface = true; break; }
        var raster = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        raster.Render(root); // actual source root: all ancestor transforms and clipping are included
        var channels = new[] { (int)(rgb & 255), (int)((rgb >> 8) & 255), (int)(rgb >> 16) };
        var expectedRaw = channels.Select(channel => (int)Math.Round(channel * alpha / 255.0)).Append((int)alpha).ToArray();
        bool MatchesPixel(byte[] pixels, int offset, int[] expected) =>
            Math.Abs(pixels[offset + 3] - expected[3]) <= 2 &&
            Enumerable.Range(0, 3).All(channel => Math.Abs(pixels[offset + channel] - expected[channel]) <= 3);
        var readings = new List<string>();
        bool matches = onSurface;
        foreach (var (label, background) in new (string, Brush?)[] { ("alpha", null), ("black", Brushes.Black), ("white", Brushes.White) })
        {
            var source = raster;
            if (background is not null)
            {
                // Compose the complete premultiplied WPF raster with an
                // actual black/white drawing, preserving the physical pixel
                // grid. The read is the same pixel in all three cases.
                var drawing = new DrawingVisual();
                using (var dc = drawing.RenderOpen())
                {
                    var rect = new Rect(0, 0, w / dpi.DpiScaleX, h / dpi.DpiScaleY);
                    dc.DrawRectangle(background, null, rect);
                    dc.DrawImage(raster, rect);
                }
                source = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                source.Render(drawing);
            }
            var pixel = new byte[4];
            source.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            var expected = channels.Select(channel => (int)Math.Round(channel * alpha / 255.0) +
                (background == Brushes.White ? 255 - alpha : 0)).Append(background is null ? alpha : 255).ToArray();
            matches &= MatchesPixel(pixel, 0, expected);
            readings.Add($"{label} actualBGRA={string.Join(",", pixel)} expectedBGRA={string.Join(",", expected)}");
        }
        Console.WriteLine($"INFORMATION presentation-root paper sample {surface.GetType().Name} local={sample} translated={position} pixel={x},{y} root={root.RenderSize} client={w}x{h} content={captureRoot.RenderSize} contentOffset={VisualTreeHelper.GetOffset(captureRoot)} surface={surface.RenderSize} dpi={dpi.DpiScaleX:F2}/{dpi.DpiScaleY:F2} opacity={surface.Opacity:F2} hit={hit?.GetType().Name ?? "none"} onSurface={onSurface} matches={matches}; {string.Join("; ", readings)}");
        if (!matches)
        {
            // Diagnose the coordinate and the actual rendered region. Never
            // accept a nearby pixel or a merely visible brush as a substitute
            // for this exact on-surface sample.
            var raw = new byte[w * h * 4];
            raster.CopyPixels(raw, w * 4, 0);
            int left = w, right = -1, top = h, bottom = -1, nonzero = 0, paperCount = 0;
            int nearest = int.MaxValue, nearestX = -1, nearestY = -1;
            for (int py = 0; py < h; py++)
            for (int px = 0; px < w; px++)
            {
                int offset = 4 * (py * w + px);
                if (raw[offset + 3] != 0)
                {
                    nonzero++;
                    left = Math.Min(left, px); right = Math.Max(right, px);
                    top = Math.Min(top, py); bottom = Math.Max(bottom, py);
                }
                if (!MatchesPixel(raw, offset, expectedRaw)) continue;
                paperCount++;
                int distance = Math.Abs(px - x) + Math.Abs(py - y);
                if (distance < nearest) { nearest = distance; nearestX = px; nearestY = py; }
            }
            var neighbours = new List<string>();
            for (int py = Math.Max(0, y - 2); py <= Math.Min(h - 1, y + 2); py++)
            for (int px = Math.Max(0, x - 2); px <= Math.Min(w - 1, x + 2); px++)
                neighbours.Add($"{px},{py}:{string.Join(",", raw.Skip((py * w + px) * 4).Take(4))}");
            Console.WriteLine($"INFORMATION raster bounds={left},{top}..{right},{bottom}; nonzero={nonzero}; expectedPaperCount={paperCount}; nearestExpected={nearestX},{nearestY} distance={nearest}; neighbourhood={string.Join(" ", neighbours)}");
            for (DependencyObject? ancestor = surface; ancestor is Visual v; ancestor = VisualTreeHelper.GetParent(v))
            {
                var offset = VisualTreeHelper.GetOffset(v);
                var clip = VisualTreeHelper.GetClip(v);
                var bounds = VisualTreeHelper.GetDescendantBounds(v);
                Console.WriteLine($"INFORMATION paper ancestor {v.GetType().Name} offset={offset} clip={clip?.Bounds.ToString() ?? "none"} bounds={bounds}");
                if (ReferenceEquals(v, root)) break;
            }
        }
        return matches;
    }

    private static bool StandalonePaperSampleMatches(FrameworkElement surface, Point sample, uint rgb, byte alpha)
    {
        // Preserve the measured, detached-summary capture already verified
        // on Windows. Live conversation visuals use full-root rasterization.
        var root = surface;
        var position = sample;
        var dpi = VisualTreeHelper.GetDpi(root);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) ||
            position.X < 0 || position.Y < 0 ||
            position.X >= root.RenderSize.Width || position.Y >= root.RenderSize.Height)
        {
            Console.WriteLine($"INFORMATION paper sample outside root: {surface.GetType().Name} local={sample} translated={position} root={root.RenderSize} surface={surface.RenderSize}");
            return false;
        }
        // Sample three physical pixels in each direction, then use the center
        // pixel. The Viewbox is an absolute region in the original visual.
        var width = 3 / dpi.DpiScaleX;
        var height = 3 / dpi.DpiScaleY;
        var region = new Rect(position.X - width / 2, position.Y - height / 2, width, height);
        var channels = new[] { (int)(rgb & 255), (int)((rgb >> 8) & 255), (int)(rgb >> 16) };
        var readings = new List<string>();
        bool matches = true;
        foreach (var (label, background) in new (string, Brush?)[] { ("alpha", null), ("black", Brushes.Black), ("white", Brushes.White) })
        {
            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
            {
                var rect = new Rect(new Point(), region.Size);
                if (background is not null) dc.DrawRectangle(background, null, rect);
                var brush = new VisualBrush(root)
                {
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = region,
                    Stretch = Stretch.Fill, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                    AutoLayoutContent = false
                };
                dc.DrawRectangle(brush, null, rect);
            }
            var bitmap = new RenderTargetBitmap(3, 3, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(1, 1, 1, 1), pixel, 4, 0);
            var expected = channels.Select(channel => (int)Math.Round(channel * alpha / 255.0) +
                (background == Brushes.White ? 255 - alpha : 0)).Append(background is null ? alpha : 255).ToArray();
            bool good = Math.Abs(pixel[3] - expected[3]) <= 2 &&
                Enumerable.Range(0, 3).All(channel => Math.Abs(pixel[channel] - expected[channel]) <= 3);
            matches &= good;
            readings.Add($"{label} actualBGRA={string.Join(",", pixel)} expectedBGRA={string.Join(",", expected)}");
        }
        Console.WriteLine($"INFORMATION paper sample {surface.GetType().Name} local={sample} translated={position} root={root.RenderSize} surface={surface.RenderSize} dpi={dpi.DpiScaleX:F2}/{dpi.DpiScaleY:F2} opacity={surface.Opacity:F2} matches={matches}; {string.Join("; ", readings)}");
        return matches;
    }

    private static void RequirePaperBrush(Brush brush, uint rgb, string surface, byte alpha = 230)
    {
        Require(brush is SolidColorBrush solid && solid.Opacity == 1 &&
            solid.Color == Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
            surface + $" must use exactly one {alpha}/255 paper-tinted background.");
    }

    private static bool OpaqueInk(Brush brush) =>
        brush is SolidColorBrush solid && solid.Color == Color.FromRgb(0x34, 0x2D, 0x2A) && solid.Opacity == 1;

    private static void CheckOffsetPaperCapture()
    {
        // An independent known-color visual, in a real borderless window.
        // Its placement is deliberately below/right of its own local bounds,
        // mirroring the bottom-aligned conversation root without using it.
        const uint rgb = 0x36A5D7;
        var known = new Border
        {
            Width = 56, Height = 32, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(230, 0x36, 0xA5, 0xD7))
        };
        var grid = new Grid { Background = Brushes.Transparent };
        grid.Children.Add(known);
        var secondBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xF7, 0xE5));
        var second = new Border
        {
            Width = 56, Height = 32, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Background = secondBrush
        };
        grid.Children.Add(second);
        var window = new Window
        {
            Content = grid, Width = 200, Height = 148, WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent,
            ShowActivated = false, ShowInTaskbar = false, UseLayoutRounding = true
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var sample = new Point(known.ActualWidth / 2, known.ActualHeight / 2);
            var offset = VisualTreeHelper.GetOffset(known);
            var dpi = VisualTreeHelper.GetDpi(known);
            int w = (int)Math.Ceiling(known.RenderSize.Width * dpi.DpiScaleX);
            int h = (int)Math.Ceiling(known.RenderSize.Height * dpi.DpiScaleY);
            Require(known.IsVisible && offset.X > known.RenderSize.Width &&
                offset.Y > known.RenderSize.Height && w > 0 && h > 0,
                "Known-color capture fixture must have a real offset beyond its local raster.");
            var legacy = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            legacy.Render(known);
            var oldPixel = new byte[4];
            legacy.CopyPixels(new Int32Rect((int)(sample.X * dpi.DpiScaleX),
                (int)(sample.Y * dpi.DpiScaleY), 1, 1), oldPixel, 4, 0);
            Console.WriteLine($"INFORMATION offset capture control: offset={offset} localRaster={w}x{h} oldBGRA={string.Join(",", oldPixel)}");
            Require(oldPixel.All(channel => channel == 0),
                "The former local-size capture of a placed visual must demonstrate the coordinate mismatch.");
            Require(PaperSampleMatches(known, sample, rgb, 230, known),
                "The actual presentation-root capture must recover the independently known translucent color.");
            Require(!PaperSampleMatches(known, sample, rgb, 255, known),
                "The corrected capture must reject an opaque expectation over the known translucent visual.");
            var currentBrush = new SolidColorBrush(Color.FromRgb(0x36, 0xA5, 0xD7));
            known.Background = currentBrush;
            window.UpdateLayout();
            Require(PaperSampleMatches(known, sample, rgb, 255, known),
                "The same presentation-root position must recover the independently known opaque color.");
            // Exercise the exact registered terminal capture and value
            // comparison with independently known Pbgra32 bytes. Mutate the
            // same brush OFF -> ON, as the existing history card does.
            byte[] ReadKnown(Border border) => CaptureInteriorPixel(window, border,
                new Point(border.ActualWidth / 2, border.ActualHeight / 2), dpi);
            byte[] opaque = [215, 165, 54, 255];
            byte[] translucent = [194, 149, 49, 230];
            byte[] secondOpaque = [229, 247, 255, 255];
            byte[] secondTranslucent = [207, 223, 230, 230];
            // Two independent mutable brushes are already resident on the
            // render channel. Interleave reads as different roles would be
            // sampled, then return to OFF to expose stale update state.
            foreach (byte alpha in new byte[] { 255, 230, 255 })
            {
                currentBrush.Color = Color.FromArgb(alpha, 0x36, 0xA5, 0xD7);
                secondBrush.Color = Color.FromArgb(alpha, 0xFF, 0xF7, 0xE5);
                var firstExpected = alpha == 255 ? opaque : translucent;
                var secondExpected = alpha == 255 ? secondOpaque : secondTranslucent;
                foreach (var (border, expected) in new[] { (known, firstExpected), (second, secondExpected) })
                {
                    var actual = ReadKnown(border);
                    Require(TerminalPaperMatches(expected, actual, alpha) &&
                        !TerminalPaperMatches(expected, actual, alpha == 255 ? (byte)230 : (byte)255),
                        $"Terminal registered paper control: expected={string.Join(",", expected)}, actual={string.Join(",", actual)}.");
                    for (int channel = 0; channel < 4; channel++)
                    {
                        var changed = actual.ToArray();
                        changed[channel] ^= 1;
                        Require(!TerminalPaperMatches(expected, changed, alpha),
                            $"Terminal BGRA value comparison ignored channel {channel}.");
                    }
                    Console.WriteLine($"INFORMATION offset terminal capture: expected={string.Join(",", expected)}, actual={string.Join(",", actual)}, alpha={alpha}; exact equal-value and wrong alpha/channel controls passed.");
                }
            }
            Console.WriteLine("PASS offset paper capture: old local crop, actual source root, alpha and light/dark controls");
        }
        finally { if (window.IsLoaded) window.Close(); }
    }

    private static void CheckConversationPaper()
    {
        CheckOffsetPaperCapture();
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        // A saved OFF is applied to a fresh panel set before any paper is
        // created, matching the MainWindow startup order.
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "conversation-paper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDirectory);
        try
        {
            var store = new DesktopPreferencesStore(settingsDirectory);
            var preference = store.Load();
            Require(preference.ConversationPaperTransparency, "Default paper ON was not loaded.");
            preference.ConversationPaperTransparency = false;
            store.Save(preference);
            var restored = new DesktopPreferencesStore(settingsDirectory).Load();
            Require(!restored.ConversationPaperTransparency, "Paper OFF did not load in a fresh store.");
            panels.SetConversationPaperTransparency(restored.ConversationPaperTransparency);
        }
        finally { Directory.Delete(settingsDirectory, recursive: true); }
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Field(string name) => typeof(DesktopPanels).GetField(name, Flags)!.GetValue(panels);
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            panels.Conversation.UpdateLayout();
        }
        var root = (FrameworkElement)panels.Conversation.Content;
        void CheckBubble(DockPanel bubble, uint rgb, string name, byte alpha, bool negativeControls = false)
        {
            Require(bubble.Opacity == 1 && bubble.IsHitTestVisible && bubble.IsVisible &&
                bubble.ActualWidth > 0 && bubble.ActualHeight > 0,
                name + " must be actually displayed with normal presentation opacity and pointer interaction.");
            var frame = (Border)bubble.Children[1];
            var tail = (System.Windows.Shapes.Polygon)bubble.Children[0];
            RequirePaperBrush(frame.Background, rgb, name, alpha);
            Require(ReferenceEquals(frame.Background, tail.Fill) && frame.Opacity == 1 && tail.Opacity == 1 &&
                frame.BorderBrush is SolidColorBrush { Color.A: 255 } &&
                tail.Stroke is SolidColorBrush { Color.A: 255 },
                name + " must share the paper between frame and tail, not fade the outline.");
            // Sample within the plain left padding at a point well away from
            // the rounded corners, content, and the border's antialiasing.
            var padding = new Point(5, frame.ActualHeight / 2);
            bool Sample() => PaperSampleMatches(frame, padding, rgb, alpha, root);
            Require(Sample(), name + " WPF padding must match the selected paper over dark and light backgrounds.");
            Require(PaperSampleMatches(tail, new Point(tail.ActualWidth / 2, tail.ActualHeight / 2), rgb, alpha, root),
                name + " WPF tail must match the same selected paper.");
            if (!negativeControls) return;
            var original = frame.Background;
            frame.Background = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            Require(!Sample(), name + " opaque-paper negative control was missed.");
            frame.Background = original;
            frame.Opacity = .78;
            Require(!Sample(), name + " whole-frame fade negative control was missed.");
            frame.Opacity = 1;
            Require(Sample(), name + " restored-paper control failed.");
        }

        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            panels.SetHistoryAutoHideMinutes(0);
            Require(panels.Conversation.AllowsTransparency && panels.Conversation.Opacity == 1 &&
                panels.Conversation.Background is SolidColorBrush { Color.A: 0 },
                "Normal conversation HWND must be transparent without a global opacity.");
            foreach (var (role, rgb) in new[] { ("assistant", 0xFFF7E5u), ("user", 0xF1F3E9u) })
            {
                var message = new ChatMessage(1, "paper-" + role, role, "通常の本文と選択", null, DateTimeOffset.UnixEpoch);
                panels.UpdateHistory([message], []);
                panels.ShowMessage(message.Id);
                Layout();
                var card = ((System.Collections.IDictionary)Field("_liveHistory")!)[message.Id]
                    ?? throw new LayoutCheckFailure("The real history card was not offered: " + role);
                var type = card.GetType();
                var bubble = (DockPanel)type.GetProperty("Card")!.GetValue(card)!;
                var body = (TextBoxBase)type.GetProperty("Body")!.GetValue(card)!;
                var bookmark = (Button)type.GetProperty("Bookmark")!.GetValue(card)!;
                Require(((NativeHistoryStack)Field("_historyStack")!).Offers(bubble),
                    "The fixture must sample an offered and arranged history card.");
                if (role == "assistant")
                {
                    CheckBubble(bubble, rgb, role + " restored OFF", 255);
                    panels.SetConversationPaperTransparency(true);
                    Layout();
                }
                CheckBubble(bubble, rgb, role, 230, negativeControls: true);
                var beforeSize = bubble.RenderSize;
                var beforeBrush = ((Border)bubble.Children[1]).Background;
                panels.SetConversationPaperTransparency(false);
                Layout();
                CheckBubble(bubble, rgb, role, 255);
                Require(ReferenceEquals(card, ((System.Collections.IDictionary)Field("_liveHistory")!)[message.Id]) &&
                    ReferenceEquals(beforeBrush, ((Border)bubble.Children[1]).Background) &&
                    bubble.RenderSize == beforeSize,
                    role + " toggle must repaint the retained card without replacing controls or changing layout.");
                panels.SetConversationPaperTransparency(true);
                Layout();
                CheckBubble(bubble, rgb, role, 230);
                Require(body.Opacity == 1 && body.Background is SolidColorBrush { Color.A: 0 } &&
                    OpaqueInk(body.Foreground) && bookmark.Opacity == 1 && OpaqueInk(bookmark.Foreground) &&
                    bookmark.Background is SolidColorBrush { Color.A: 255 },
                    "History selection/body/action controls must remain unchanged and fully visible.");
            }
            panels.FocusInput();
            panels.SetDraftText("操作する下書き");
            Layout();
            var composer = (DockPanel)Field("_composerBubble")!;
            CheckBubble(composer, 0xF1F3E9, "Composer", 230, negativeControls: true);
            var editor = panels.MessageInput;
            editor.Select(1, 3);
            var focus = Keyboard.FocusedElement;
            var destination = panels.DraftDestination;
            var composerSize = composer.RenderSize;
            var lastPlan = Field("_lastConversationPlan");
            var idleSince = Field("_historyIdleSince");
            panels.SetConversationPaperTransparency(false);
            Require(ReferenceEquals(lastPlan, Field("_lastConversationPlan")) &&
                Equals(idleSince, Field("_historyIdleSince")),
                "Paint change must not publish a plan or reset the idle clock.");
            Layout();
            CheckBubble(composer, 0xF1F3E9, "Composer", 255);
            Require(ReferenceEquals(composer, Field("_composerBubble")) && composer.RenderSize == composerSize &&
                Keyboard.FocusedElement == focus && panels.DraftDestination == destination,
                "Paper toggle must repaint without plan publication, user-idle restart, focus or destination change.");
            panels.SetConversationPaperTransparency(true);
            Layout();
            CheckBubble(composer, 0xF1F3E9, "Composer", 230);
            Require(editor.IsEnabled && !editor.IsReadOnly && editor.Opacity == 1 &&
                editor.Background is SolidColorBrush { Color.A: 0 } && OpaqueInk(editor.Foreground) &&
                OpaqueInk(editor.CaretBrush) && editor.SelectionStart == 1 && editor.SelectionLength == 3 &&
                editor.SelectedText == "作する" && panels.DraftText == "操作する下書き" &&
                panels.SendButton.Opacity == 1 && OpaqueInk(panels.SendButton.Foreground) &&
                panels.SendButton.Background is SolidColorBrush { Color.A: 255 },
                "Composer text, selection, caret, draft ownership and send action must keep their normal behavior.");
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckConversationPlanPublication()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var read = new HashSet<string>(StringComparer.Ordinal);
        var panels = new DesktopPanels(owner, () => { }, () => { }, ids => read.UnionWith(ids), () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object? Field(string name) => type.GetField(name, Flags)!.GetValue(panels);
        object? Invoke(string name, params object[] args) => type.GetMethod(name, Flags)!.Invoke(panels, args);
        object? Card(string id) => ((System.Collections.IDictionary)Field("_liveHistory")!)[id];
        long Applies() => (long)Field("_conversationPlanApplications")!;
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            panels.Conversation.UpdateLayout();
        }
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var message = new ChatMessage(1, "publication", "assistant", "残すべき本文とカード", null, DateTimeOffset.UnixEpoch);
            panels.UpdateHistory([message], [message.Id]);
            panels.ShowMessage(message.Id);
            panels.FocusInput();
            panels.SetDraftText("選択中の下書き");
            Layout();
            panels.MessageInput.Select(1, 3);
            var selection = (panels.MessageInput.SelectionStart, panels.MessageInput.SelectionLength, panels.MessageInput.CaretIndex);
            var focus = Keyboard.FocusedElement;
            var draftDestination = panels.DraftDestination;
            var draftText = panels.DraftText;
            var card = Card(message.Id) ?? throw new LayoutCheckFailure("The fixture requires the real offered card.");
            var target = (HistoryCardClickTracker.Target)card.GetType().GetProperty("Gesture")!.GetValue(card)!;
            var body = (TextBox)card.GetType().GetProperty("Body")!.GetValue(card)!;
            var rect = body.GetRectFromCharacterIndex(2);
            var point = body.TranslatePoint(new Point(rect.Left + 1, rect.Top + rect.Height / 2), target.Bubble);
            var hit = target.Bubble.InputHitTest(point)!;
            Require(HistoryCardClickTracker.Classify(target, hit, point) == HistoryCardClickTracker.Region.BookmarkText,
                "Real selectable text must enter the current bookmark gesture lease.");
            var tracker = (HistoryCardClickTracker)Field("_historyCardClicks")!;
            var marks = 0;
            panels.BookmarksChanged += _ => marks++;
            tracker.Press(target, hit, point, 1, ModifierKeys.None);
            tracker.Release(target, hit, point, ModifierKeys.None);
            Require(tracker.ContinuesPending(hit, MouseButton.Left, 2, ModifierKeys.None, _ => point), "Initial lease missing.");

            var before = Applies();
            var scale = NativeDesktop.Scale(panels.Conversation);
            var dpi = VisualTreeHelper.GetDpi(panels.Conversation);
            var bounds = NativeDesktop.Bounds(panels.Conversation);
            var size = NativeDesktop.ClientSize(panels.Conversation);
            var side = (OverlaySide)Field("_side")!;
            var losingBounds = new ScreenRect(bounds.X, bounds.Y, 1, 1);
            var fullHeight = area.Height - 2 * Math.Max(1, (int)Math.Floor(10 * scale));
            var losing = Invoke("PlanConversation", new OverlayPlacement(losingBounds, side), fullHeight, scale, 1, 1, dpi, true)!;
            var winning = Invoke("PlanConversation", new OverlayPlacement(bounds, side), fullHeight, scale,
                size.Width, size.Height, dpi, true)!;
            bool Preserved() => ReferenceEquals(card, Card(message.Id)) &&
                tracker.ContinuesPending(hit, MouseButton.Left, 2, ModifierKeys.None, _ => point) &&
                Keyboard.FocusedElement == focus &&
                selection == (panels.MessageInput.SelectionStart, panels.MessageInput.SelectionLength, panels.MessageInput.CaretIndex) &&
                draftDestination == panels.DraftDestination && draftText == panels.DraftText &&
                marks == 0 && read.Count == 0 && panels.CombinedUnreadCount == 1;
            Require(Applies() == before && Preserved(), "Rejected detached candidates cannot mutate live controls or consume gestures.");
            var losingHistory = losing.GetType().GetProperty("History")!.GetValue(losing)!;
            var winningHistory = winning.GetType().GetProperty("History")!.GetValue(winning)!;
            var losingRows = (Array)losingHistory.GetType().GetProperty("Rows")!.GetValue(losingHistory)!;
            var winningRows = (Array)winningHistory.GetType().GetProperty("Rows")!.GetValue(winningHistory)!;
            Require(losingRows.Length == 0 && winningRows.Length == 1,
                "The losing candidate must really omit the old card, and the winning one retain it.");
            // Force an accepted application once, then repeat the equivalent
            // plan. This counts application, not WPF's internal layout passes.
            type.GetField("_lastConversationPlan", Flags)!.SetValue(panels, null);
            Invoke("PublishConversation", winning);
            Require(Applies() == before + 1 && Preserved(), "Exactly one accepted application preserves actual card and input ownership.");
            Invoke("PublishConversation", winning);
            Require(Applies() == before + 1 && Preserved(), "Equivalent accepted plan must be a no-op.");
            // Deliberate negative control: publishing the rejected plan (the
            // old behavior) is detectable by the same preservation assertion.
            Invoke("PublishConversation", losing);
            Require(!Preserved(), "Negative control must detect application of an omitted live card.");
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckAttachmentPreviewPublication()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object? Field(string name) => type.GetField(name, Flags)!.GetValue(panels);
        object Card(string id) => ((System.Collections.IDictionary)Field("_liveHistory")!)[id]
            ?? throw new LayoutCheckFailure("Missing attachment test card " + id);
        object Preview(string id)
        {
            var card = Card(id);
            return ((System.Collections.IEnumerable)card.GetType().GetProperty("AttachmentPreviews")!.GetValue(card)!).Cast<object>().Single();
        }
        Image PreviewImage(object preview) => (Image)preview.GetType().GetProperty("Image")!.GetValue(preview)!;
        bool Attempted(object preview) => (bool)preview.GetType().GetProperty("Attempted")!.GetValue(preview)!;
        string Feedback(object preview) => ((TextBlock)preview.GetType().GetProperty("Feedback")!.GetValue(preview)!).Text;
        string Diagnostics(string id)
        {
            var card = Card(id);
            var element = (FrameworkElement)card.GetType().GetProperty("Card")!.GetValue(card)!;
            var strip = (FrameworkElement)card.GetType().GetProperty("AttachmentStrip")!.GetValue(card)!;
            var stack = (FrameworkElement)Field("_historyStack")!;
            var origin = PresentationSource.FromVisual(element) is not null
                ? element.TranslatePoint(new Point(0, 0), panels.Conversation) : new Point(double.NaN, double.NaN);
            bool laidOut = (bool)type.GetMethod("IsLaidOutHistoryCard", Flags)!.Invoke(panels, [element])!;
            return $"id={id}, visible={element.IsVisible}, strip={strip.IsVisible}, laidOut={laidOut}, " +
                $"card={origin}/{element.ActualWidth}x{element.ActualHeight}, window={panels.Conversation.ActualWidth}x{panels.Conversation.ActualHeight}, " +
                $"stackValid={stack.IsMeasureValid}/{stack.IsArrangeValid}, arrangeQueued={Field("_arrangeQueued")}, " +
                $"displayCommitQueued={Field("_historyDisplayCommitQueued")}, pump={Field("_attachmentPreviewPumpRunning")}";
        }
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            // A completion resumes at Normal and can enqueue a Background
            // display commit behind a Background test marker. Drain the actual
            // dispatcher contract (normal/render/background) before checking,
            // without a timed delay or calls to the preview pump itself.
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        var pending = new List<(string Id, TaskCompletionSource<BitmapSource?> Completion, Action Unavailable)>();
        panels.LoadAttachmentPreviewRequested += (id, _, unavailable) =>
        {
            var completion = new TaskCompletionSource<BitmapSource?>();
            pending.Add((id, completion, unavailable));
            return completion.Task;
        };
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var file = new MessageAttachment(Guid.NewGuid(), "fixture.png", 100, new string('0', 64));
            var old = new ChatMessage(1, "old-preview", "assistant", "古い添付", null, DateTimeOffset.UnixEpoch)
                { Attachments = [file], Thread = new ThreadMembership("first", 1), ThreadTitle = "first" };
            var current = new ChatMessage(2, "new-preview", "assistant", "新しい添付", null, DateTimeOffset.UnixEpoch.AddSeconds(1))
                { Attachments = [new MessageAttachment(Guid.NewGuid(), "new-fixture.png", 100, new string('1', 64))], Thread = new ThreadMembership("second", 1), ThreadTitle = "second" };
            panels.UpdateHistory([old], []);
            panels.RevealMessage(old.Id);
            Layout();
            Require(pending.Count == 1 && pending[0].Id == old.Id, "The first real attachment request must be held.");
            var oldPreview = Preview(old.Id);
            panels.UpdateHistory([current], []);
            panels.RevealMessage(current.Id);
            Layout();
            var newPreview = Preview(current.Id);
            var newCard = Card(current.Id);
            var before = (long)Field("_conversationPlanApplications")!;
            Require(pending.Count == 1 && Attempted(oldPreview) && !Attempted(newPreview) &&
                (bool)Field("_attachmentPreviewPumpRunning")!,
                "One old request must still own the pump while the new card is offered. " + Diagnostics(current.Id));
            var oldFeedback = Feedback(oldPreview);
            var newFeedback = Feedback(newPreview);
            pending[0].Unavailable();
            Require(Feedback(oldPreview) == oldFeedback && Feedback(newPreview) == newFeedback,
                "A stale unavailable callback must not alter either the obsolete or the current card.");
            pending[0].Completion.SetResult(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4));
            Layout();
            Require(PreviewImage(oldPreview).Source is null && PreviewImage(newPreview).Source is null &&
                ReferenceEquals(newCard, Card(current.Id)) && (long)Field("_conversationPlanApplications")! == before,
                "Old completion cannot paint or reflow the newly offered card.");
            Require(!Attempted(oldPreview),
                "The obsolete request must have retired, not merely still be awaiting its UI continuation. " + Diagnostics(current.Id));
            Require(pending.Count == 2 && pending[1].Id == current.Id && Attempted(newPreview),
                "The currently offered request must start after an obsolete one retires. " +
                $"requests={string.Join(",", pending.Select(item => item.Id))}, " + Diagnostics(current.Id));
            pending[1].Completion.SetResult(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4));
            Layout();
            Require(PreviewImage(newPreview).Source is not null && PreviewImage(newPreview).Visibility == Visibility.Visible,
                "A relevant attachment completion still publishes its image. " + Diagnostics(current.Id));
        }
        finally
        {
            panels.PrepareForShutdown();
            foreach (var item in pending) item.Completion.TrySetResult(null);
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckHistoryWheelBoundaryAndOverlay()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object Field(string name) => type.GetField(name, Flags)!.GetValue(panels)!;
        object Card(string id) => ((System.Collections.IDictionary)Field("_liveHistory"))[id]!;
        FrameworkElement Element(string id) => (FrameworkElement)Card(id).GetType().GetProperty("Card")!.GetValue(Card(id))!;
        TextBoxBase Body(string id) => (TextBoxBase)Card(id).GetType().GetProperty("Body")!.GetValue(Card(id))!;
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        void Wheel(int delta, long timestamp, long generation)
        {
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, delta, new(timestamp, generation));
            Layout();
        }
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var bar = (ScrollBar)Field("_historyScrollBar");
            var shortMessage = new ChatMessage(1, "scroll-short", "assistant", "短文", null, DateTimeOffset.UnixEpoch);
            panels.UpdateHistory([shortMessage], []);
            panels.RevealMessage(shortMessage.Id);
            Layout();
            Require(!bar.IsVisible, "All short history fits: the window overlay must be absent.");
            var longMessage = new ChatMessage(2, "scroll-long", "assistant",
                string.Join("\n", Enumerable.Range(1, 300).Select(i => $"本文 {i} これは長い履歴です。")), null, DateTimeOffset.UnixEpoch.AddSeconds(1));
            panels.UpdateHistory([longMessage], []);
            panels.RevealMessage(longMessage.Id);
            panels.OpenBoth();
            Layout();
            type.GetMethod("SetHistoryCollapsed", Flags)!.Invoke(panels, [longMessage.Id, false]);
            Layout();
            var body = Body(longMessage.Id);
            var element = Element(longMessage.Id);
            var maximum = body.ExtentHeight - body.ViewportHeight;
            Require(maximum > 200 && bar.IsVisible && panels.HistoryOpen && panels.ComposerOpen &&
                Math.Abs(bar.Maximum - maximum) < .01 && Math.Abs(bar.ViewportSize - body.ViewportHeight) < .01,
                $"Long sole card and actual physical overlay must be active; max={maximum}/{bar.Maximum}, viewport={body.ViewportHeight}/{bar.ViewportSize}, bar={bar.IsVisible}.");
            // Compare the exact same WPF tree with overlay painted and hidden;
            // no changes to card/body rect, width or native wrapping viewport.
            object Geometry() => (element.TranslatePoint(new Point(), panels.Conversation),
                element.ActualWidth, element.ActualHeight, body.TranslatePoint(new Point(), panels.Conversation),
                body.ActualWidth, body.ActualHeight, body.ExtentHeight, body.ViewportHeight);
            var original = Geometry();
            var root = (FrameworkElement)Field("_conversationRoot");
            var bodyRight = body.TranslatePoint(new Point(body.ActualWidth, 0), root).X;
            var barLeft = bar.TranslatePoint(new Point(), root).X;
            Require(barLeft >= bodyRight && bar.ActualWidth <= NativeConversationLayout.HistoryOverlayWidth + .01,
                $"Overlay must use the existing outside margin, bar={barLeft}, bodyRight={bodyRight}.");
            type.GetField("_updatingHistoryScrollBar", Flags)!.SetValue(panels, true);
            bar.Visibility = Visibility.Hidden;
            panels.Conversation.UpdateLayout();
            Require(!bar.IsVisible && Equals(original, Geometry()), "Overlay visibility cannot alter layout, body wrapping or card position.");
            type.GetField("_updatingHistoryScrollBar", Flags)!.SetValue(panels, false);
            type.GetMethod("UpdateHistoryScrollBar", Flags)!.Invoke(panels, null);
            Layout();
            Require(bar.IsVisible && Equals(original, Geometry()), "Restored bar does not change the retained history layout.");
            // Exercise the real WPF template's Thumb routed drag and
            // track repeat-button command, not a direct call to SeekHistory.
            bar.ApplyTemplate();
            var track = (Track)bar.Template.FindName("PART_Track", bar)!;
            var thumb = track.Thumb;
            body.ScrollToHome();
            Layout();
            Require(thumb.ActualHeight > 0 && track.ActualHeight > thumb.ActualHeight &&
                Math.Abs(track.Maximum - maximum) < .01 && Math.Abs(track.ViewportSize - body.ViewportHeight) < .01,
                "The actual template Track uses the physical native range and has a draggable thumb.");
            var travel = track.ActualHeight - thumb.ActualHeight;
            double ThumbY() => thumb.TranslatePoint(new Point(), track).Y;
            var top = ThumbY();
            var expectedHeight = track.ActualHeight * body.ViewportHeight / body.ExtentHeight;
            Require(Math.Abs(thumb.ActualHeight - Math.Max(thumb.MinHeight, expectedHeight)) < 3,
                $"Thumb must represent physical viewport/extent: actual={thumb.ActualHeight}, expected={expectedHeight}, track={track.ActualHeight}.");
            body.ScrollToEnd();
            Layout();
            var bottom = ThumbY();
            Require(Math.Abs(bar.Value - maximum) < .01 && Math.Abs(track.Value - maximum) < .01 &&
                bottom - top >= travel - 3 && travel > 20,
                $"Physical thumb travels almost its full lane from actual top to bottom: top={top}, bottom={bottom}, travel={travel}.");
            body.ScrollToHome();
            Layout();
            thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            thumb.RaiseEvent(new DragDeltaEventArgs(0, travel * .45) { RoutedEvent = Thumb.DragDeltaEvent });
            thumb.RaiseEvent(new DragCompletedEventArgs(0, travel * .45, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Layout();
            Require(body.VerticalOffset > maximum * .2 && panels.HistoryOpen && panels.ComposerOpen,
                "Actual Thumb drag routed through ScrollBar changes the offered body only.");
            var beforePage = body.VerticalOffset;
            Require(track.IncreaseRepeatButton.Command == ScrollBar.PageDownCommand,
                "The visible lower track uses the native page-down command.");
            var repeat = track.IncreaseRepeatButton;
            var clickable = Enumerable.Range(1, 9).Select(i => repeat.TranslatePoint(
                new Point(repeat.ActualWidth / 2, repeat.ActualHeight * i / 10), bar))
                .Any(point => bar.InputHitTest(point) is Visual target &&
                    (ReferenceEquals(target, repeat) || repeat.IsAncestorOf(target)));
            Require(clickable, "A painted lower track portion really hit-tests to the native page action.");
            ScrollBar.PageDownCommand.Execute(null, repeat);
            Layout();
            Require(body.VerticalOffset > beforePage && panels.HistoryOpen && panels.ComposerOpen,
                "The actual track command advances history, without window-stage transition.");
            // RangeValue automation uses the same native handler.
            var range = (IRangeValueProvider?)new ScrollBarAutomationPeer(bar).GetPattern(PatternInterface.RangeValue);
            Require(range is not null && !range.IsReadOnly, "One native accessible range is exposed.");
            range!.SetValue(maximum * .8);
            Layout();
            Require(body.VerticalOffset > maximum * .7 && panels.HistoryOpen && panels.ComposerOpen &&
                Math.Abs(bar.Value - body.VerticalOffset) < .01,
                "Direct scrollbar movement reads the actual long body without changing stages.");
            Require(thumb.CaptureMouse(), "The real Thumb must take capture for the drag writeback test.");
            try
            {
                var requested = maximum * .45;
                bar.Value = requested;
                Layout();
                // Even a subsequent actual-view update may not snap the
                // thumb away from the pointer during capture.
                body.ScrollToVerticalOffset(maximum * .1);
                Layout();
                Require(Math.Abs(bar.Value - requested) < .01 && bar.IsMouseCaptureWithin,
                    "During Thumb capture, the accepted body projection cannot overwrite the user's value.");
            }
            finally { thumb.ReleaseMouseCapture(); }
            Layout();
            Require(bar.IsVisible && !bar.IsMouseCaptureWithin && Math.Abs(bar.Value - body.VerticalOffset) < .01,
                "Releasing the drag restores actual body-offset projection without changing windows.");
            body.ScrollToVerticalOffset(Math.Max(0, maximum - 20));
            Layout();
            Wheel(-120, 1000, 1);
            Require(body.VerticalOffset >= maximum - 1 && panels.HistoryOpen, "First wheel reaches actual lower endpoint.");
            Wheel(-120, 1200, 1);
            Require(panels.HistoryOpen, "Following physical notch in same lease must not close history.");
            Wheel(120, 1300, 1);
            Require(body.VerticalOffset < maximum - 1 && panels.HistoryOpen, "Direction reversal reads immediately.");
            Wheel(-120, 1400, 1);
            Wheel(-120, 1600, 1);
            Require(panels.HistoryOpen, "Returning to end within same lease remains at history.");
            Wheel(-60, 1850, 2);
            Require(panels.HistoryOpen && panels.ComposerOpen, "New high-resolution half-notch is not a complete stage input.");
            Wheel(-60, 1870, 2);
            Require(!panels.HistoryOpen && panels.ComposerOpen, "A new edge-directed lease permits exactly the existing next stage.");
            Wheel(-360, 1900, 2);
            Require(!panels.HistoryOpen && panels.ComposerOpen, "One lease cannot skip the composer stage.");
            panels.OpenBoth();
            panels.CloseComposer();
            Layout();
            type.GetMethod("SetHistoryCollapsed", Flags)!.Invoke(panels, [longMessage.Id, false]);
            Layout();
            body = Body(longMessage.Id);
            body.ScrollToEnd();
            Layout();
            var topTestMaximum = body.ExtentHeight - body.ViewportHeight;
            Wheel(120, 2200, 3);
            Require(body.VerticalOffset < topTestMaximum - 1 && !panels.ComposerOpen && panels.HistoryOpen,
                "History-only upward gesture reads the body before composer opening.");
            body.ScrollToHome();
            Layout();
            Wheel(120, 2400, 3);
            Require(!panels.ComposerOpen, "The same upper-reaching lease cannot open the composer.");
            Wheel(120, 2650, 4);
            Require(panels.ComposerOpen && panels.HistoryOpen,
                "A new upper-edge gesture allows the existing composer-opening stage.");
            body.ScrollToEnd();
            Layout();
            panels.ResetWheelJourney();
            panels.SetDraftText("保存する下書き");
            var destination = panels.DraftDestination;
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.Navigation, -360, new(3000, 5));
            Layout();
            Require(!panels.HistoryOpen && panels.ComposerOpen, "Explicit navigation retains the existing next-stage action.");
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.Navigation, 120, new(3010, 5));
            Layout();
            Require(panels.HistoryOpen && panels.ComposerOpen && panels.DraftDestination == destination &&
                panels.DraftText == "保存する下書き", "Explicit navigation reverses without waiting and preserves draft ownership.");
            // Discrete history selection is not a native content extent.
            panels.SetDraftText("");
            var rows = Enumerable.Range(0, 35).Select(i => new ChatMessage(100 + i, $"scroll-card-{i}", "assistant",
                $"カード {i}", null, DateTimeOffset.UnixEpoch.AddMinutes(i + 10))).ToArray();
            panels.UpdateHistory(rows, []);
            panels.SelectLatest();
            Layout();
            Require(!bar.IsVisible && (bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [rows[^1].Id])!,
                "A short latest card does not gain a scrollbar just because many prior cards exist.");
            panels.CloseComposer();
            panels.RevealMessage(rows[0].Id);
            Layout();
            Require((bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [rows[0].Id])! &&
                (bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [rows[1].Id])! && !bar.IsVisible,
                "Multiple wholly fitted short cards have no continuous physical viewport overflow.");
            panels.UpdateHistory(rows.Take(2).ToArray(), []);
            panels.RevealMessage(rows[0].Id);
            Layout();
            Require((bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [rows[0].Id])! &&
                (bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [rows[1].Id])! && !bar.IsVisible,
                "All displayable short cards fit: no bar and no archive-ratio placeholder.");

        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckHistoryBodyBoundaryWithNeighbors()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object Field(string name) => type.GetField(name, Flags)!.GetValue(panels)!;
        object Card(string id) => ((System.Collections.IDictionary)Field("_liveHistory"))[id]!;
        TextBoxBase Body(string id) => (TextBoxBase)Card(id).GetType().GetProperty("Body")!.GetValue(Card(id))!;
        bool Offered(string id) => (bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [id])!;
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        void Wheel(int delta, long timestamp, long generation)
        {
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, delta, new(timestamp, generation));
            Layout();
        }
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            const string threadId = "neighbor-thread";
            var past = Enumerable.Range(0, 80).Select(i => new ChatMessage(100 + i, $"neighbor-{i}", "assistant",
                $"以前の短文 {i}", null, DateTimeOffset.UnixEpoch.AddSeconds(i))
                { Thread = new ThreadMembership(threadId, i + 1), ThreadTitle = "境界検査" }).ToArray();
            var giant = new ChatMessage(200, "neighbor-giant", "assistant",
                string.Join("\n", Enumerable.Range(1, 300).Select(i => $"長大な履歴 {i}。")), null, DateTimeOffset.UnixEpoch.AddSeconds(100))
                { Thread = new ThreadMembership(threadId, 81), ThreadTitle = "境界検査" };
            var after = new ChatMessage(201, "neighbor-after", "assistant", "後ろの短文", null, DateTimeOffset.UnixEpoch.AddSeconds(101))
                { Thread = new ThreadMembership(threadId, 82), ThreadTitle = "境界検査" };
            panels.UpdateHistory(past.Append(giant).Append(after).ToArray(), []);
            var bar = (ScrollBar)Field("_historyScrollBar");
            string? DetailEnd() => type.GetField("_detailEndAnchor", Flags)!.GetValue(panels) as string;
            string Diagnostics()
            {
                var projected = (HistoryRow[])Field("_history");
                var rendered = (HistoryRow[])Field("_renderedRows");
                var stack = (FrameworkElement)Field("_historyStack");
                var live = (System.Collections.IDictionary)Field("_liveHistory");
                var candidate = live[giant.Id];
                var element = candidate?.GetType().GetProperty("Card")?.GetValue(candidate) as FrameworkElement;
                var candidateBody = candidate?.GetType().GetProperty("Body")?.GetValue(candidate) as TextBoxBase;
                return $"detail={DetailEnd()}, projected={projected.Length}, " +
                    $"offered=[{string.Join(",", rendered.Where(row => Offered(row.Id)).Select(row => row.Id))}], " +
                    $"candidate={element?.Visibility}/{element?.IsVisible}, body={candidateBody?.Visibility}/{candidateBody?.IsVisible}, " +
                    $"bodyValid={candidateBody?.IsMeasureValid}/{candidateBody?.IsArrangeValid}, bodyHeight={candidateBody?.ActualHeight}, " +
                    $"extent={candidateBody?.ExtentHeight}, view={candidateBody?.ViewportHeight}, offset={candidateBody?.VerticalOffset}, " +
                    $"stackValid={stack.IsMeasureValid}/{stack.IsArrangeValid}, arranging={Field("_arranging")}, " +
                    $"arrangeQueued={Field("_arrangeQueued")}, commitQueued={Field("_historyDisplayCommitQueued")}, " +
                    $"bar={bar.Visibility}/{bar.IsVisible}, range={bar.Maximum}/{bar.ViewportSize}/{bar.Value}, " +
                    $"barOwnsBody={candidateBody is not null && ReferenceEquals(type.GetField("_historyScrollBarBody", Flags)!.GetValue(panels), candidateBody)}";
            }
            void ShowGiant()
            {
                // Use the product's explicit message-target detail navigation.
                // RevealMessage alone supplies only a starting candidate and
                // default bottom priority can offer the following short row
                // while the giant is merely measured and hidden.
                if ((type.GetField("_openedThread", Flags)!.GetValue(panels) as string) != threadId)
                    type.GetMethod("OpenThread", Flags)!.Invoke(panels, [threadId, true, giant.Id]);
                else
                    type.GetMethod("ArrangeDetailAtEnd", Flags)!.Invoke(panels, [giant.Id, true]);
                panels.CloseComposer();
                Layout();
                panels.ResetWheelJourney();
                var projected = (HistoryRow[])Field("_history");
                Require(projected.Length == 82 && projected[79].Id == past[^1].Id &&
                    projected[80].Id == giant.Id && projected[81].Id == after.Id &&
                    DetailEnd() == giant.Id && panels.HistoryOpen && !panels.ComposerOpen,
                    "Fixture must select the explicit giant detail target with both genuine neighbors. " + Diagnostics());
                Require(Offered(giant.Id) && !Offered(past[^1].Id) && !Offered(after.Id) &&
                    Body(giant.Id).IsVisible && Body(giant.Id).IsArrangeValid && Body(giant.Id).IsMeasureValid &&
                    PresentationSource.FromVisual(Body(giant.Id)) is not null &&
                    Body(giant.Id).ActualHeight > 0,
                    "A measured but hidden candidate is not a real giant viewport. " + Diagnostics());
            }
            ShowGiant();
            var body = Body(giant.Id);
            var max = body.ExtentHeight - body.ViewportHeight;
            Require(max > 200 && bar.IsVisible && Math.Abs(bar.Maximum - max) < .01 &&
                Math.Abs(bar.ViewportSize - body.ViewportHeight) < .01,
                "The actual giant viewport is independent of its 80 older cards and successor. " + Diagnostics());
            // The former projection divided body travel into one ordinal
            // unit among all 82 rows. Verify actual offset and thumb travel,
            // without selecting any of the surrounding cards.
            bar.ApplyTemplate();
            var track = (Track)bar.Template.FindName("PART_Track", bar)!;
            body.ScrollToHome();
            Layout();
            var thumbTop = track.Thumb.TranslatePoint(new Point(), track).Y;
            body.ScrollToEnd();
            Layout();
            var thumbBottom = track.Thumb.TranslatePoint(new Point(), track).Y;
            var travel = track.ActualHeight - track.Thumb.ActualHeight;
            Require(thumbBottom - thumbTop >= travel - 3 && travel > 20 && Math.Abs(bar.Value - max) < .01,
                $"Surrounding rows must not compress giant-body thumb progress; top={thumbTop}, bottom={thumbBottom}, travel={travel}.");
            var observed = new List<double>();
            panels.HistoryMovementCommitted += (_, _, units) => observed.Add(units);
            body.ScrollToHome();
            Layout();
            body.ScrollToVerticalOffset(20);
            Layout();
            Require(observed.Count == 0, "Programmatic offset changes are not local movement evidence.");
            var actualBefore = body.VerticalOffset;
            Require(actualBefore > .01 && actualBefore <= 48.01, "Fixture must begin within one real wheel step of the edge.");
            var inputAt = Environment.TickCount64;
            Wheel(120, inputAt, 100);
            Require(body.VerticalOffset <= .01 && observed.Count == 1 &&
                Math.Abs(observed[0] + actualBefore / 48) < .02,
                "Actual clamped body offset, not wheel delta, supplies one correlated observation.");
            Wheel(120, inputAt + 1, 100);
            Require(observed.Count == 1, "An additional same-lease endpoint notch provides no movement evidence.");
            panels.ResetWheelJourney();
            Wheel(120, Environment.TickCount64, 101);
            Require(Offered(past[^1].Id) && observed.Count == 2 && observed[1] == -1,
                "Only a committed visible adjacent row contributes a discrete observation.");
            ShowGiant();
            body = Body(giant.Id);
            max = body.ExtentHeight - body.ViewportHeight;
            // Drive the production body event path and wire it directly to
            // the selection state, not a synthetic six-unit offer. The real
            // owned wheel continuation sends one notch at a time at Input
            // priority; do not drain the dispatcher between each command.
            // The product reconciles pending visible layout and measures only
            // actual viewport travel, even if ScrollChanged coalesces.
            Require(max >= 288, "Fixture must fit six real body units.");
            body.ScrollToHome();
            Layout();
            panels.ResetWheelJourney();
            // Exercise the initial routed wheel and its owned logical
            // continuation separately. Both must report the real history
            // route, unlike ordinary panel input or non-history wheel.
            var initialRoutes = new List<bool>();
            void RecordRoute(bool historyWheel) => initialRoutes.Add(historyWheel);
            panels.PanelWheelInput += RecordRoute;
            try
            {
                body.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent });
                Layout();
                Require(initialRoutes.SequenceEqual(new[]{true}) && body.VerticalOffset > 0,
                    "Initial routed history wheel must be observed once as the actual history route.");
                var afterInitialOffset = body.VerticalOffset;
                panels.ContinueOwnedWheelAt(ScrollGestureTarget.DraftEditor, -120,
                    new(Environment.TickCount64, 103));
                Layout();
                Require(initialRoutes.SequenceEqual(new[]{true,false}) &&
                    Math.Abs(afterInitialOffset-body.VerticalOffset) < .01,
                    "Wheel on a non-history owned route retains ordinary input protection, not history travel.");
            }
            finally { panels.PanelWheelInput -= RecordRoute; }
            body.ScrollToHome();
            Layout();
            panels.ResetWheelJourney();
            void RunActualRapid(CharacterReactionState reaction, long lastSample, long virtualOrigin,
                long generation, bool readerAlreadyOpen, bool delayInitialPresentation = false)
            {
                var movementCount = observed.Count;
                // Keep the real WPF layout/owned wheel/movement events, but
                // map their input/commit observations onto a deterministic
                // short virtual interval. The state tests independently cover
                // delayed confirmations. CPU/render speed must not turn this
                // logical rapid episode into a slow one.
                var physicalOrigin = Environment.TickCount64 - 200;
                long lastInput = virtualOrigin;
                var routes = new List<bool>();
                var wake = new ReactionFrameWake();
                wake.NoteSample(lastSample);
                long virtualNow = lastSample;
                int prioritySamples = 0;
                ReactionFrame? firstRapid = null;
                var productArtwork = new CharacterReactionArtwork(BundledReactionDrawing.LoadBitmap("Mascot.png"),
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reaction-fixture-"+Guid.NewGuid().ToString("N")), true);
                var displayed = new Image { Source = productArtwork.RestingImage };
                bool rejectedPresentation = false, publishedConfusion=false;
                void FeedMovement(long inputAt, long committedAt, double units)
                {
                    Require(committedAt >= inputAt, "Confirmed WPF movement cannot precede its originating input.");
                    var virtualInput = virtualOrigin + inputAt - physicalOrigin;
                    virtualNow = virtualInput+1;
                    reaction.ObserveHistoryMovement(virtualInput, virtualNow, units);
                    if (wake.TryQueue(virtualNow, reaction.NeedsPriorityHistoryFrame(virtualNow)))
                        panels.Conversation.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                        {
                            if (!wake.TryTake(virtualNow, reaction.NeedsPriorityHistoryFrame(virtualNow))) return;
                            ++prioritySamples;
                            wake.NoteSample(virtualNow);
                            var sampled = reaction.Sample(virtualNow,deferConfusionPresentation:true);
                            var proposedImage = productArtwork.Frame(sampled.Artwork,sampled.ArtworkProgress,sampled.GazeX,sampled.GazeY,sampled.ArtworkCell);
                            if (sampled.RequiresPresentationCommit &&
                                !reaction.CommitPreparedConfusion(virtualNow+(delayInitialPresentation?210:0)))
                            {
                                rejectedPresentation=true;
                                return; // product must never assign an expired provisional image
                            }
                            displayed.Source = proposedImage;
                            publishedConfusion |= sampled.Pose==ReactionPose.Confusion;
                            firstRapid ??= sampled;
                        }));
                }
                void FeedInput(bool historyWheel)
                {
                    routes.Add(historyWheel);
                    reaction.ObservePanelInput(lastInput, historyWheel);
                }
                void ClearMovement() => reaction.ResetHistoryMovement();
                panels.HistoryMovementCommitted += FeedMovement;
                panels.HistoryMovementReset += ClearMovement;
                panels.PanelWheelInput += FeedInput;
                try
                {
                    for (int notch=0; notch<6; notch++)
                    {
                        var at = physicalOrigin + notch * 20;
                        lastInput = virtualOrigin + at - physicalOrigin;
                        panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, -120, new(at,generation));
                    }
                    Layout();
                    var rapidTravel = observed.Skip(movementCount).Sum();
                    Require(routes.Count == 6 && routes.All(history => history) &&
                        observed.Count > movementCount && rapidTravel >= 5.99 &&
                        Math.Abs(body.VerticalOffset / 48 - rapidTravel) < .02,
                        "Six actual one-notch history commands without an idle dispatcher drain must confirm only real visible traversal and the history route.");
                    Require(prioritySamples is >= 1 and <= 4, "Real WPF movement must wake the shared Input-priority sample at bounded cadence.");
                    if(delayInitialPresentation)
                    {
                        Require(rejectedPresentation && !publishedConfusion,
                            "A real WPF prepared image whose first presentation is stale is never assigned.");
                    }
                    else if (readerAlreadyOpen)
                    {
                        var firstStow=WorkActivityCells.Path(WorkActivityCells.Cell.ReadDown,WorkActivityCells.Cell.Idle)[0];
                        Require(firstRapid is { Pose: ReactionPose.WorkActivity } && firstRapid.Value.ArtworkCell==(int)firstStow,
                            "An active Reader receives the same causal wake and enters its authored return, not a direct confusion pose.");
                    }
                    else
                    {
                        Require(firstRapid is { Pose: ReactionPose.Confusion, ArtworkCell: 0 } &&
                            reaction.Sample(lastInput+121).Pose == ReactionPose.Confusion,
                            "Real WPF confirmed movement selects during rapid operation despite upward gaze, not after quiet.");
                        Require(reaction.Sample(lastInput+741).Pose == ReactionPose.Look,
                            "Neutral return restores ordinary gaze without a delayed second response.");
                    }
                }
                finally
                {
                    panels.HistoryMovementCommitted -= FeedMovement;
                    panels.HistoryMovementReset -= ClearMovement;
                    panels.PanelWheelInput -= FeedInput;
                }
            }

            // Every normal wheel surface can semantically browse the actual
            // visible body. Ownership/route alone must not decide evidence.
            var mixedRoutes = new List<bool>();
            var mixedTrace = new List<string>();
            panels.PanelWheelInput += mixedRoutes.Add;
            panels.MotionTrace = (category,detail) => { if(category=="commit") mixedTrace.Add(detail); };
            try
            {
                foreach(var route in new[] { ScrollGestureTarget.History, ScrollGestureTarget.Navigation,
                    ScrollGestureTarget.Mascot, ScrollGestureTarget.Composer })
                {
                    body.ScrollToHome(); Layout(); panels.ResetWheelJourney();
                    var beforeCount = observed.Count;
                    var beforeRoute = mixedRoutes.Count;
                    panels.ContinueOwnedWheelAt(route,-120,new(Environment.TickCount64,200+(int)route));
                    Layout();
                    Require(observed.Count==beforeCount+1 && Math.Abs(observed[^1]-body.VerticalOffset/48)<.02 &&
                        mixedRoutes.Skip(beforeRoute).SequenceEqual(new[]{true}),
                        $"Actual history movement through {route} must have the same semantic evidence.");
                }
                Require(new[]{"WheelHistory","WheelNavigation","WheelMascot","WheelComposer"}
                    .All(kind=>mixedTrace.Any(line=>line.StartsWith(kind+" body",StringComparison.Ordinal))),
                    "Diagnostic correlation distinguishes all four wheel surfaces without exposing identities.");
                body.ScrollToHome(); Layout(); panels.ResetWheelJourney();
                var arrowCount=observed.Count;
                ((RepeatButton)Field("_newer")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Layout();
                Require(observed.Count==arrowCount+1 && body.VerticalOffset>0 && mixedTrace.Any(line=>line.StartsWith("Arrow body",StringComparison.Ordinal)),
                    "Actual arrow Click routes through the same presented movement ledger.");
                body.ScrollToHome(); Layout(); panels.ResetWheelJourney();
                var thumbCount=observed.Count;
                bar.Value=Math.Min(96,bar.Maximum); Layout();
                Require(observed.Count==thumbCount,"Programmatic ScrollBar.Value is not user-history evidence.");
                body.ScrollToHome(); Layout(); bar.ApplyTemplate();
                var motionThumb=((Track)bar.Template.FindName("PART_Track",bar)!).Thumb;
                Require(motionThumb.CaptureMouse(),"Scrollbar route fixture must capture the real thumb.");
                try
                {
                    motionThumb.RaiseEvent(new DragStartedEventArgs(0,0){RoutedEvent=Thumb.DragStartedEvent});
                    motionThumb.RaiseEvent(new DragDeltaEventArgs(0,Math.Max(2,travel*.3)){RoutedEvent=Thumb.DragDeltaEvent});
                    Layout();
                    Require(observed.Count>thumbCount && body.VerticalOffset>0 &&
                        mixedTrace.Any(line=>line.StartsWith("ScrollBar body",StringComparison.Ordinal)),
                        "Captured real Thumb DragDelta produces only actually confirmed body displacement.");
                    motionThumb.RaiseEvent(new DragCompletedEventArgs(0,travel*.3,false){RoutedEvent=Thumb.DragCompletedEvent});
                }
                finally { motionThumb.ReleaseMouseCapture(); }
            }
            finally { panels.PanelWheelInput -= mixedRoutes.Add; panels.MotionTrace=null; }
            // A history/list/detail switch counts a changed actual presented
            // viewport once. A provider/programmatic update is not an input.
            var viewChanges=new List<double>();
            void RecordView(long _,long __,double units)=>viewChanges.Add(units);
            panels.HistoryMovementCommitted += RecordView;
            try
            {
                var modeButton=(Button)Field("_historyMode");
                modeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Layout();
                Require(viewChanges.SequenceEqual(new[]{1d}),"Actual detail->thread-list button commits one presentation change.");
                var summaries=(System.Collections.IDictionary)Field("_threadCards");
                var summary=summaries.Values.Cast<object>().Select(c=>c.GetType().GetField("Item1")!.GetValue(c))
                    .OfType<Border>().Select(b=>b.Child).OfType<Button>().First(b=>b.IsVisible);
                summary.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Layout();
                Require(viewChanges.SequenceEqual(new[]{1d,1d}),"Actual thread summary entry commits one changed detail viewport.");
                modeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Layout();
                Require(viewChanges.SequenceEqual(new[]{1d,1d,1d}),"Repeated opposite navigation is a separate visible change.");
                var beforeRefresh=viewChanges.Count;
                panels.UpdateHistory(past.Append(giant).Append(after).ToArray(), [after.Id]); Layout();
                Require(viewChanges.Count==beforeRefresh,"A receipt/reprojection is not an explicit view operation.");
                panels.UpdateHistory(past.Append(giant).Append(after).ToArray(), []); Layout();
            }
            finally { panels.HistoryMovementCommitted -= RecordView; }
            ShowGiant(); body=Body(giant.Id); body.ScrollToHome(); Layout(); panels.ResetWheelJourney();

            var reaction = new CharacterReactionState(false, (min, _) => min, _ => true);
            reaction.ObserveStartup(true, true, 0);
            reaction.Sample(1020);
            reaction.ObserveCursor((0, -1));
            Require(reaction.Sample(1500).Pose == ReactionPose.Look, "Fixture has active ordinary upward gaze.");
            RunActualRapid(reaction,1500,1800,102,readerAlreadyOpen:false);

            // Same physical layout route, this time while the reader really
            // holds the shared prop. Core checks its complete safe exit;
            // this WPF test detects a missing causal wake while occupied.
            body.ScrollToHome();
            Layout();
            panels.ResetWheelJourney();
            var reader = new CharacterReactionState(false,(min,_)=>min,_=>true);
            reader.ObserveStartup(true,true,0); reader.Sample(1020);
            reader.ObserveReaderActivity("fixture-reader",15000,1100);
            long readerAt=2100;
            var readerFrame=reader.Sample(readerAt);
            var readerCell=WorkActivityCells.Cell.ReachStart;
            Require(readerFrame.Pose==ReactionPose.WorkActivity && readerFrame.ArtworkCell==(int)readerCell,
                "Reader fixture begins its real authored entry.");
            foreach(var cell in WorkActivityCells.Path(readerCell,WorkActivityCells.Cell.ReadDown))
            {
                readerAt+=WorkActivityCells.Duration(readerCell);
                readerFrame=reader.Sample(readerAt);
                Require(readerFrame.Pose==ReactionPose.WorkActivity && readerFrame.ArtworkCell==(int)cell,
                    "Reader fixture moves through authored entry to the open scroll.");
                readerCell=cell;
            }
            Require(readerCell==WorkActivityCells.Cell.ReadDown,"Reader fixture holds the open scroll.");
            reader.ObserveCursor((0,-1),direct:false);
            RunActualRapid(reader,readerAt,readerAt+70,104,readerAlreadyOpen:true);
            ShowGiant();
            body = Body(giant.Id);
            max = body.ExtentHeight - body.ViewportHeight;
            // Real body movement reaches the upper endpoint; a further same
            // physical lease previously selected the preceding card instead.
            body.ScrollToVerticalOffset(20);
            Layout();
            Wheel(120, 1000, 1);
            Require(body.VerticalOffset <= 1 && Offered(giant.Id) && bar.Value <= 1, "Initial upper movement reaches actual top.");
            Wheel(120, 1249, 1);
            Require(Offered(giant.Id) && !Offered(past[^1].Id) && !panels.ComposerOpen &&
                ReferenceEquals(body, Body(giant.Id)) && body.VerticalOffset <= 1,
                "Upper endpoint does not leak to preceding card during the occupied lease (old implementation failed here).");
            Wheel(-120, 1300, 1);
            Require(Offered(giant.Id) && body.VerticalOffset > 1, "Immediate reversal still scrolls the same body.");
            Wheel(120, 1350, 1);
            Wheel(120, 1351, 1);
            Require(Offered(giant.Id) && body.VerticalOffset <= 1, "Returning to the same edge does not release ownership.");
            Wheel(120, 1601, 2);
            Require(Offered(past[^1].Id) && DetailEnd() is null && !Offered(giant.Id) && !bar.IsVisible,
                "The exact quiet boundary permits the adjacent short card; its actual content fits and hides the bar.");
            ShowGiant();
            body = Body(giant.Id);
            max = body.ExtentHeight - body.ViewportHeight;
            body.ScrollToVerticalOffset(max - 20);
            Layout();
            Wheel(-120, 2000, 3);
            Require(body.VerticalOffset >= max - 1 && Offered(giant.Id), "Initial lower movement reaches actual bottom.");
            Wheel(-120, 2249, 3);
            Require(Offered(giant.Id) && !Offered(after.Id) && body.VerticalOffset >= max - 1,
                "Lower endpoint also does not leak to its adjacent card in the same physical lease.");
            // Deliberate negative control removes the boundary latch without
            // changing any viewport/neighbor; that permits the old transition.
            panels.ResetWheelJourney();
            Wheel(-120, 2250, 3);
            Require(Offered(after.Id) && DetailEnd() is null && !Offered(giant.Id) && !bar.IsVisible,
                "Negative control: without the retained body lease, the same endpoint selects the successor. " + Diagnostics());
            ShowGiant();
            body = Body(giant.Id);
            body.ScrollToVerticalOffset(body.ExtentHeight - body.ViewportHeight - 20);
            Layout();
            Wheel(-120, 2600, 4);
            Wheel(-120, 2849, 4);
            Require(Offered(giant.Id), "Positive repeat holds the lower endpoint.");
            Wheel(-120, 3099, 5);
            Require(Offered(after.Id) && DetailEnd() is null && !Offered(giant.Id) && !bar.IsVisible && panels.HistoryOpen,
                "New lower-edge lease selects the successor, not a window-stage transition. " + Diagnostics());
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckHistoryNormalBodyNavigation()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object? Field(string name) => type.GetField(name, Flags)!.GetValue(panels);
        bool Offered(string id) => (bool)type.GetMethod("IsOfferedHistoryRow", Flags)!.Invoke(panels, [id])!;
        TextBoxBase Body(string id)
        {
            var card = ((System.Collections.IDictionary)Field("_liveHistory")!)[id]
                ?? throw new LayoutCheckFailure("Missing normal-history card " + id);
            return (TextBoxBase)card.GetType().GetProperty("Body")!.GetValue(card)!;
        }
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        void Wheel(int delta, long timestamp, long generation)
        {
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, delta, new(timestamp, generation));
            Layout();
        }
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var earlier = new ChatMessage(1, "normal-scroll-earlier", "assistant", "前の短い発言", null, DateTimeOffset.UnixEpoch);
            var giant = new ChatMessage(2, "normal-scroll-giant", "assistant",
                string.Join("\n", Enumerable.Range(1, 300).Select(i => $"通常履歴の長文 {i}。")), null, DateTimeOffset.UnixEpoch.AddSeconds(1));
            var latest = new ChatMessage(3, "normal-scroll-latest", "assistant", "次の短い発言", null, DateTimeOffset.UnixEpoch.AddSeconds(2));
            panels.UpdateHistory([earlier, giant, latest], []);
            panels.RevealMessage(latest.Id);
            panels.CloseComposer();
            Layout();
            var bar = (ScrollBar)Field("_historyScrollBar")!;
            string Diagnostics()
            {
                var rows = (HistoryRow[])Field("_renderedRows")!;
                return $"anchor={Field("_anchorId")}, pinned={Field("_pinnedHistoryAnchor")}, " +
                    $"expanded={Field("_expandedHistoryCard")}, detail={Field("_detailEndAnchor")}, " +
                    $"offered=[{string.Join(",", rows.Where(row => Offered(row.Id)).Select(row => row.Id))}], " +
                    $"arrangeQueued={Field("_arrangeQueued")}, bar={bar.Visibility}/{bar.IsVisible}, range={bar.Maximum}/{bar.ViewportSize}/{bar.Value}";
            }
            TextBoxBase EnterGiantFromLatest(long time, long generation)
            {
                panels.SelectLatest();
                Layout();
                panels.ResetWheelJourney();
                Require(Offered(latest.Id) && !bar.IsVisible && Field("_openedThread") is null && Field("_detailEndAnchor") is null,
                    "Normal history begins at the actual short latest row, not a detail view. " + Diagnostics());
                Wheel(120, time, generation);
                Require(Offered(giant.Id) && Equals(Field("_pinnedHistoryAnchor"), giant.Id),
                    "Ordinary history wheel selects the preceding giant row. " + Diagnostics());
                // Same disclosure handler as clicking the offered card.
                type.GetMethod("SetHistoryCollapsed", Flags)!.Invoke(panels, [giant.Id, false]);
                Layout();
                panels.ResetWheelJourney();
                var body = Body(giant.Id);
                Require(Offered(giant.Id) && !Offered(earlier.Id) && !Offered(latest.Id) &&
                    body.IsVisible && body.IsArrangeValid && body.IsMeasureValid && body.ActualHeight > 0 &&
                    PresentationSource.FromVisual(body) is not null && Field("_detailEndAnchor") is null,
                    "Ordinary navigation and disclosure must really offer the sole giant body. " + Diagnostics());
                Require(body.ExtentHeight - body.ViewportHeight > 200 && bar.IsVisible &&
                    Math.Abs(bar.Maximum - (body.ExtentHeight - body.ViewportHeight)) < .01 &&
                    Math.Abs(bar.ViewportSize - body.ViewportHeight) < .01,
                    "The actual normal-history giant has a physical scrollbar. " + Diagnostics());
                return body;
            }
            var current = EnterGiantFromLatest(1000, 1);
            current.ScrollToVerticalOffset(20);
            Layout();
            Wheel(120, 1500, 2);
            Require(current.VerticalOffset <= 1 && Offered(giant.Id), "Ordinary giant reaches its real upper edge.");
            Wheel(120, 1749, 2);
            Require(Offered(giant.Id) && !Offered(earlier.Id) && !panels.ComposerOpen &&
                ReferenceEquals(current, Body(giant.Id)) && current.VerticalOffset <= 1,
                "Same ordinary-history gesture cannot leave the upper edge. " + Diagnostics());
            Wheel(120, 1999, 3);
            Require(Offered(earlier.Id) && Equals(Field("_pinnedHistoryAnchor"), earlier.Id) && !bar.IsVisible,
                "New upper-edge gesture selects the preceding ordinary card. " + Diagnostics());
            current = EnterGiantFromLatest(2300, 4);
            var maximum = current.ExtentHeight - current.ViewportHeight;
            current.ScrollToVerticalOffset(maximum - 20);
            Layout();
            Wheel(-120, 2700, 5);
            Require(current.VerticalOffset >= maximum - 1 && Offered(giant.Id), "Ordinary giant reaches its real lower edge.");
            Wheel(-120, 2949, 5);
            Require(Offered(giant.Id) && !Offered(latest.Id) && current.VerticalOffset >= maximum - 1,
                "Same ordinary-history gesture cannot leave the lower edge. " + Diagnostics());
            Wheel(-120, 3199, 6);
            Require(Offered(latest.Id) && Equals(Field("_pinnedHistoryAnchor"), latest.Id) && !bar.IsVisible,
                "New lower-edge gesture selects the succeeding ordinary card. " + Diagnostics());
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckHistoryExternalScrollOverlay()
    {
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132,
            Height = 140, ShowActivated = false, ShowInTaskbar = false };
        var panels = new DesktopPanels(owner, () => { }, () => { }, _ => { }, () => { });
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DesktopPanels);
        object Card(string id) => ((System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!)[id]!;
        TextBoxBase Body(string id) => (TextBoxBase)Card(id).GetType().GetProperty("Body")!.GetValue(Card(id))!;
        void Layout()
        {
            panels.Conversation.UpdateLayout();
            panels.Conversation.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        void Wheel(int delta, long timestamp, long generation)
        {
            panels.ContinueOwnedWheelAt(ScrollGestureTarget.History, delta, new(timestamp, generation));
            Layout();
        }
        owner.Show();
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            NativeDesktop.SetBounds(owner, new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140));
            panels.Attach();
            var bar = (ScrollBar)type.GetField("_historyScrollBar", Flags)!.GetValue(panels)!;
            // Separate projection/unknown-range scenario on the same production
            // entry, with one acquired long external card and genuine cursor.
            var cloudId = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
            var identity = new CloudConversationIdentity("chatgpt", "scroll-fixture", "opaque-scroll");
            var cloud = new CloudConversationThread(cloudId, new CloudConversationMetadata(identity, "work",
                "過去取得可能", true, null, null, DateTimeOffset.UnixEpoch.AddMinutes(4), DateTimeOffset.UnixEpoch.AddMinutes(3), "履歴"));
            var latest = new CloudCachedMessage("cloud-scroll-latest", cloudId, new("remote-scroll", "assistant",
                string.Join("\n", Enumerable.Range(1, 300).Select(i => $"外部履歴 {i} これは長い履歴です。")), DateTimeOffset.UnixEpoch.AddMinutes(3), DateTimeOffset.UnixEpoch.AddMinutes(3), 1, true, true));
            var requests = new List<(string ThreadId, string? Before)>();
            Action<string, string?, bool> observer = (threadId, before, _) => requests.Add((threadId, before));
            type.GetEvent("CloudHistoryRequested", Flags)!.GetAddMethod(true)!.Invoke(panels, [observer]);
            void Publish(CloudThreadHistoryState state)
            {
                type.GetMethod("UpdateCloudHistory", Flags)!.Invoke(panels, [1L, "chatgpt", "scroll-fixture", new[] { cloud },
                    new[] { latest }, new[] { state }, Array.Empty<string>()]);
                Layout();
            }
            panels.UpdateHistory([], []);
            Publish(new CloudThreadHistoryState(cloudId, false, true, null));
            panels.SelectLatest();
            type.GetMethod("NavigateThreadTitle", Flags)!.Invoke(panels, [cloudId, true]);
            panels.CloseComposer();
            Layout();
            Require(requests.SequenceEqual(new[] { (cloudId, (string?)null) }),
                "Opening an existing cached detail still initiates the ordinary fresh/latest request.");
            // The real MainWindow callback releases the request in finally;
            // the reader publishes loading and completed snapshots. An
            // unchanged cached view alone cannot retire that request.
            Publish(new CloudThreadHistoryState(cloudId, true, true, null));
            panels.ReleaseCloudHistoryRequest(cloudId, null);
            Publish(new CloudThreadHistoryState(cloudId, false, true, null));
            type.GetMethod("SetHistoryCollapsed", Flags)!.Invoke(panels, [latest.MessageId, false]);
            Layout();
            var externalBody = Body(latest.MessageId);
            externalBody.ScrollToHome();
            Layout();
            bar.ApplyTemplate();
            var marker = (System.Windows.Shapes.Path)bar.Template.FindName("OlderMarker", bar)!;
            Require(bar.IsVisible && marker.IsVisible && !marker.IsHitTestVisible &&
                Equals(bar.Tag, "MoreOlder") && ((string)bar.ToolTip).Contains("全長未確定") &&
                ((string)bar.ToolTip).Contains("取得可能") && Math.Abs(bar.Maximum - (Body(latest.MessageId).ExtentHeight - Body(latest.MessageId).ViewportHeight)) < .01,
                "Provider unknown length is labeled as loaded scope; the range contains exactly one acquired row.");
            var beforeOlder = requests.Count;
            Wheel(120, 3000, 3);
            Require(requests.Count == beforeOlder + 1 && requests.Last() == (cloudId, latest.MessageId) && !panels.ComposerOpen,
                "Real upper boundary requests the existing older cursor, not the composer.");
            Wheel(120, 3200, 3);
            Require(requests.Count == beforeOlder + 1 && !panels.ComposerOpen &&
                marker.IsVisible && Equals(bar.Tag, "PendingOlder") && ((string)bar.ToolTip).Contains("取得待ち"),
                "Pending external history is not a terminal stage and does not duplicate the cursor request.");
            Wheel(-120, 3300, 3);
            Require(externalBody.VerticalOffset > 0 && panels.HistoryOpen,
                "Reverse direction still reads the acquired body while older retrieval waits.");
            Publish(new CloudThreadHistoryState(cloudId, true, true, null));
            panels.ReleaseCloudHistoryRequest(cloudId, latest.MessageId);
            Publish(new CloudThreadHistoryState(cloudId, false, false, null, VerifiedRange: true));
            Require(bar.IsVisible && !marker.IsVisible && bar.Tag is null && Math.Abs(bar.Maximum - (Body(latest.MessageId).ExtentHeight - Body(latest.MessageId).ViewportHeight)) < .01 &&
                !((string)bar.ToolTip).Contains("全長未確定"),
                "A completed verified cursor (no additional rows) removes the unknown-range marker, not the actual long-body scrollbar.");
            // A later independently observed incomplete range is not an
            // available cursor or a request in progress. It has its own
            // open-ended marker and accessible description.
            Publish(new CloudThreadHistoryState(cloudId, false, false, "取得範囲未確定", VerifiedRange: false, HistoryMayHaveGaps: true));
            Require(bar.IsVisible && marker.IsVisible && Equals(bar.Tag, "UnknownOlder") &&
                ((string)bar.ToolTip).Contains("続行先未確認") && ((string)bar.ToolTip).Contains("全長未確定") &&
                requests.Count == beforeOlder + 1 && panels.HistoryOpen && !panels.ComposerOpen,
                "A provider gap without a known cursor remains distinct from successful completion or pending retrieval.");
        }
        finally
        {
            panels.PrepareForShutdown();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckHistoryOverlayGeometry()
    {
        var bubbleMethod = typeof(DesktopPanels).GetMethod("Bubble", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        foreach (var width in new[] { 112.0, 245.0, 320.0 })
        foreach (var side in new[] { OverlaySide.Left, OverlaySide.Right, OverlaySide.Above, OverlaySide.Below })
        foreach (var translucent in new[] { false, true })
        {
            var root = new NativeConversationLayout { UseLayoutRounding = true, ClipToBounds = true };
            var stack = new NativeHistoryStack();
            var bar = new ScrollBar { Orientation = Orientation.Vertical, Width = NativeConversationLayout.HistoryOverlayWidth,
                Maximum = 5, ViewportSize = 1, Value = 2, OverridesDefaultStyle = true };
            bar.SetResourceReference(FrameworkElement.StyleProperty, "HistoryOverlayScrollBar");
            var title = new TextBlock { Text = "見出し", TextTrimming = TextTrimming.CharacterEllipsis };
            var action = new Button { Content = "☆", Width = 24, Height = 24, Padding = new Thickness(0) };
            var header = new DockPanel();
            DockPanel.SetDock(action, Dock.Right);
            header.Children.Add(action);
            header.Children.Add(title);
            var link = new Hyperlink(new Run("リンク")) { NavigateUri = new Uri("https://example.com") };
            var rich = new RichTextBox(new FlowDocument(new Paragraph(link))) { IsReadOnly = true, Height = 52, Padding = new Thickness(0) };
            rich.Document.PagePadding = new Thickness(0);
            var plain = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 44,
                Text = "狭い幅で折り返しを確認するための本文" };
            var image = new Image { Source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4),
                Height = 24, Stretch = Stretch.Uniform };
            var content = new StackPanel();
            foreach (var child in new FrameworkElement[] { header, rich, plain, image }) content.Children.Add(child);
            var paper = new SolidColorBrush(Color.FromArgb(translucent ? (byte)200 : (byte)255, 255, 247, 229));
            var bubble = (DockPanel)bubbleMethod.Invoke(null, [content, paper, side])!;
            var summary = (Border)DesktopPanels.BuildThreadSummary(new HistoryRow("summary", null, "summary", "一覧の題名", "取得済み"),
                () => { }, 2026, paper);
            stack.Children.Add(summary);
            stack.Children.Add(bubble);
            stack.SetMinimumCardHeight(20);
            root.History = stack;
            root.HistoryOverlay = bar;
            root.Children.Add(stack);
            root.Children.Add(bar);
            root.SetClientBudget(width, 600);
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            void Layout()
            {
                root.Measure(new Size(width, 600));
                root.Arrange(new Rect(0, 0, width, root.DesiredSize.Height));
                root.UpdateLayout();
            }
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
            var observed = new FrameworkElement[] { stack, summary, (FrameworkElement)summary.Child, bubble, header, title, action, rich, plain, image };
            (Rect[], Size, double, double) Snapshot() => (observed.Select(Bounds).ToArray(), root.DesiredSize, plain.ExtentHeight, rich.ExtentHeight);
            Layout();
            Require(stack.Offers(summary) && stack.Offers(bubble), "Geometry fixture must offer both actual surfaces.");
            var a = Snapshot();
            var lane = Bounds(bar);
            foreach (var element in observed.Skip(4).Prepend((FrameworkElement)summary.Child))
                Require(!lane.IntersectsWith(Bounds(element)),
                    $"Overlay lane intersects existing interactive/readable content: {element.GetType().Name}, scale={scale}, width={width}, side={side}.");
            var tail = (FrameworkElement)bubble.Children[0];
            var overlap = Rect.Intersect(lane, Bounds(tail));
            if (!overlap.IsEmpty && overlap.Width > .01 && overlap.Height > .01)
            {
                var point = new Point(overlap.X + overlap.Width / 2 - lane.X, overlap.Y + overlap.Height / 2 - lane.Y);
                Require(bar.Clip is { } clip && !clip.FillContains(point), "Actual tail intersection must be excluded from painting and hit testing.");
                Require(new RectangleGeometry(new Rect(bar.RenderSize)).FillContains(point),
                    "Negative control: the uncut lane would cover the existing tail.");
            }
            bar.Visibility = Visibility.Hidden;
            Layout();
            var b = Snapshot();
            Require(a.Item1.SequenceEqual(b.Item1) && a.Item2 == b.Item2 && a.Item3 == b.Item3 && a.Item4 == b.Item4,
                $"Non-occupying geometry changed at scale={scale}, width={width}, side={side}, translucent={translucent}.");
        }
    }

    private static void CheckConversationLayout()
    {
        var type = typeof(DesktopPanels);
        var owner = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Width = 132, Height = 140, ShowActivated = false };
        DesktopPanels? panelTarget = null;
        var explicitlyRead = new HashSet<string>(StringComparer.Ordinal);
        var panels = new DesktopPanels(owner, () => { }, () => panelTarget!.OpenUnread(),
            ids => explicitlyRead.UnionWith(ids), () => panelTarget!.FocusInput());
        panelTarget = panels;
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object? Invoke(string name, params object[] args)
        {
            // Private WPF inspection remains reflection-based, but changes to
            // signatures must fail with the affected fixture operation, not a null reference.
            var method = type.GetMethod(name, Flags);
            if (method is null || method.GetParameters().Length != args.Length)
                throw new LayoutCheckFailure($"Fixture method signature changed: {name} ({args.Length} arguments).");
            return method.Invoke(panels, args);
        }
        var window = (Window)type.GetProperty("Conversation")!.GetValue(panels)!;
        var root = (FrameworkElement)window.Content;
        var stack = (Panel)type.GetField("_historyStack", Flags)!.GetValue(panels)!;
        var editor = (TextBox)type.GetProperty("MessageInput")!.GetValue(panels)!;
        // A history card can be measured before its theme template exists.
        // Keep the startup regression in the same Windows conversation test.
        Phase("History metrics before template");
        var measuringBody = (TextBox)type.GetMethod("HistoryBodyBox", Flags | BindingFlags.Static)!.Invoke(null, null)!;
        measuringBody.Template = null;
        var metrics = HistoryBodyMeasurement.Measure(measuringBody, "一行目\r\n二行目\r\n三行目\r\n四行目",
            220d, new DpiScale(1, 1), 3);
        var previews = metrics.Excerpts;
        var full = metrics.FullHeight;
        Require(measuringBody.Template is null && previews.Length == 3 && double.IsFinite(full) && full > 0,
            "An untemplated history body could not produce three whole-line previews.");
        var third = previews[2];
        var preview = third.Text;
        var previewHeight = third.Height;
        Require(preview == "一行目\r\n二行目\r\n三行目" && previewHeight > 0 && previewHeight < full,
            "Pre-template formatting miscounted explicit line breaks or the expanded/preview heights.");

        // The panel's final offers must reflect the native height budget,
        // not just which cards were supplied by the history projection.
        var fitStack = new NativeHistoryStack();
        fitStack.SetMinimumCardHeight(20d);
        var olderFitCard = new Border { Height = 70 };
        var latestFitCard = new Border { Height = 85 };
        fitStack.Children.Add(olderFitCard);
        fitStack.Children.Add(latestFitCard);
        void FitLayout(double height = 110d)
        {
            fitStack.Measure(new Size(300d, height));
            fitStack.Arrange(new Rect(0, 0, 300d, height));
        }
        bool IsOffered(UIElement element) => fitStack.Offers(element);
        FitLayout(180d);
        Require(IsOffered(olderFitCard) && IsOffered(latestFitCard), "Both cards must first receive a valid slot.");
        FitLayout();
        Require(!IsOffered(olderFitCard) && IsOffered(latestFitCard) && Math.Abs(latestFitCard.ActualHeight - 85d) < .01,
            "A fitting bottom card must not inherit the top card's leftover height.");
        Require(olderFitCard.Visibility == Visibility.Hidden && !olderFitCard.IsHitTestVisible,
            "A previously arranged candidate outside the new history slots must leave the visible surface.");
        FitLayout(180d);
        Require(IsOffered(olderFitCard) && olderFitCard.Visibility == Visibility.Visible &&
            olderFitCard.IsHitTestVisible && Math.Abs(olderFitCard.ActualHeight - 70d) < .01,
            "An excluded candidate must remain measurable and return at full height when it fits again.");
        FitLayout();
        fitStack.SetPinFirst(true);
        FitLayout();
        Require(IsOffered(olderFitCard), "Explicit navigation must retain its leading anchor.");
        fitStack.SetPinFirst(false);
        fitStack.SetExpandedCardIndex(0);
        olderFitCard.Height = 90d;
        FitLayout();
        Require(IsOffered(olderFitCard) && !IsOffered(latestFitCard) &&
            Math.Abs(olderFitCard.ActualHeight - 90d) < .01,
            "Expanding an older card must retain the clicked card instead of losing its open state to a newer row.");

        Phase("owner.Show");
        owner.Show();
        Phase("owner.Show completed");
        try
        {
            var area = NativeDesktop.WorkArea(owner);
            var edge = new ScreenRect(area.Right - 136, area.Bottom - 144, 132, 140);
            NativeDesktop.SetBounds(owner, edge);
            Phase("panels.Attach");
            Invoke("Attach");
            Phase("panels.Attach completed");
            void Layout(string stage)
            {
                Phase(stage + ": UpdateLayout");
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                Phase(stage + ": layout settled");
            }
            void RequireDisclosure(Button button, bool expanded, string action)
            {
                var glyph = expanded ? "⌄" : "⌃";
                Require(Equals(button.Content, glyph) && Equals(button.ToolTip, action) &&
                    System.Windows.Automation.AutomationProperties.GetName(button) == action,
                    "Disclosure must show the current state and describe the next action separately.");
            }
            var runtimeToggle = (Button)type.GetProperty("RuntimeToggleButton", Flags)!.GetValue(panels)!;
            var runtimeActions = (Panel)runtimeToggle.Parent!;
            var statusContent = (Panel)runtimeActions.Parent!;
            var runtimeSummary = (TextBlock)type.GetProperty("RuntimeSummary", Flags)!.GetValue(panels)!;
            var runtimeDetail = (TextBlock)type.GetProperty("RuntimeDetail", Flags)!.GetValue(panels)!;
            var actionRow = statusContent.Children.IndexOf(runtimeActions);
            Require(actionRow >= 0 && actionRow < statusContent.Children.IndexOf(runtimeSummary) &&
                actionRow < statusContent.Children.IndexOf(runtimeDetail),
                "Like a history card, the status disclosure must stay above its expandable content.");
            Invoke("SetRuntimeDetails", false, "合成の詳細", "合成の要約");
            RequireDisclosure(runtimeToggle, false, "接続状態の詳細を開く");
            Require(runtimeSummary.Visibility == Visibility.Visible && runtimeDetail.Visibility == Visibility.Collapsed,
                "Collapsed status must show only its summary.");
            Invoke("SetRuntimeDetails", true, "合成の詳細", "合成の要約");
            RequireDisclosure(runtimeToggle, true, "接続状態の詳細を閉じる");
            Require(runtimeSummary.Visibility == Visibility.Collapsed && runtimeDetail.Visibility == Visibility.Visible,
                "Expanded status must show details below the same disclosure.");
            Invoke("SetRuntimeDetails", false, "", "");
            RequireDisclosure(runtimeToggle, false, "接続状態の詳細を開く");

            var topic = string.Join("\r\n", Enumerable.Range(1, 10).Select(i =>
                $"{i:D2} 合成の検証文です。日本語とABC123を混ぜた段落を折り返して表示します。次の行に続く文章を最後まで読めるか確認します。"))
                + "\r\n最終行：語😀 gypqç";
            Require(topic.Length is >= 550 and <= 750, "Keep the production fixture near 600 characters.");
            var longText = topic + "\r\n" + string.Concat(Enumerable.Repeat("ABC123折り返し😀", 350)) + "\r\n末尾gypq語\r\n";
            var history = new[]
            {
                new ChatMessage(1, "topic-user", "user", topic, null, DateTimeOffset.UnixEpoch),
                new ChatMessage(2, "topic-assistant", "assistant", topic, "topic-user", DateTimeOffset.UnixEpoch),
                new ChatMessage(3, "long", "assistant", longText, "topic-user", DateTimeOffset.UnixEpoch)
            };
            Invoke("UpdateHistory", history, Array.Empty<string>());

            var fixtureHistory = (NativeHistoryStack)stack;
            DockPanel ActiveCard()
            {
                var active = fixtureHistory.Children.OfType<DockPanel>()
                    .FirstOrDefault(card => fixtureHistory.Offers(card) && card.IsVisible);
                return active ?? throw new InvalidOperationException("No offered and visible production history card.");
            }
            void ShowFixture(string id)
            {
                // Typography fixtures must explicitly display their target.
                // Passive ShowMessage may leave a later, taller card offered
                // and retain this earlier card only as a measured candidate.
                Invoke("ShowMessage", id);
                type.GetField("_pinnedHistoryAnchor", Flags)!.SetValue(panels, id);
                Invoke("Arrange");
            }
            (DockPanel Card, Border Frame, TextBox Body) Active()
            {
                var card = ActiveCard();
                var frame = (Border)card.Children[1];
                return (card, frame, (TextBox)((DockPanel)frame.Child).Children[1]);
            }
            void ExerciseNativeTextHit(TextBox box)
            {
                // The production-shaped, attached read-only TextBox must still
                // support point-to-text and selection. UI Automation invokes
                // native hit-testing without moving the operator's pointer.
                var peer = new TextBoxAutomationPeer(box);
                var provider = peer.GetPattern(PatternInterface.Text) as ITextProvider;
                Require(provider is not null, "The retained history body lost its native text provider.");
                Phase("history UIA RangeFromPoint");
                var pixel = box.PointToScreen(new Point(box.ActualWidth / 4, box.ActualHeight / 3));
                var hit = provider!.RangeFromPoint(pixel);
                Require(hit is not null, "The native history TextBox cannot hit-test its live attached viewport.");
                hit!.ExpandToEnclosingUnit(TextUnit.Character);
                hit.Select();
                Require(box.SelectionLength > 0, "Point-to-text did not select content in the retained TextBox.");
                var emoji = box.Text.IndexOf("😀", StringComparison.Ordinal);
                Require(emoji >= 0, "The original Unicode fixture lost its emoji.");
                var selectionStart = box.SelectionStart;
                var selectionLength = box.SelectionLength;
                box.Select(emoji, "😀".Length);
                Require(box.SelectedText == "😀", "The live native control did not retain the original emoji for selection/copy.");
                box.Select(selectionStart, selectionLength);
                Phase("history UIA selection completed");
            }
            void InsideClient(FrameworkElement element)
            {
                var (nativeWidth, nativeHeight) = NativeDesktop.ClientSize(window);
                var scale = VisualTreeHelper.GetDpi(root).DpiScaleX;
                var point = element.TranslatePoint(new Point(0, 0), root);
                Require(point.X >= -1 / scale && point.Y >= -1 / scale &&
                    (point.X + element.ActualWidth) * scale <= nativeWidth + 1 &&
                    (point.Y + element.ActualHeight) * scale <= nativeHeight + 1,
                    "A production bubble escapes the native HWND client.");
            }

            foreach (var id in new[] { "topic-user", "topic-assistant" })
            {
                Phase("ShowMessage " + id);
                ShowFixture(id);
                Layout(id);
                var bounds = NativeDesktop.Bounds(window);
                Require(bounds.X >= area.X && bounds.Y >= area.Y &&
                    bounds.Right <= area.Right && bounds.Bottom <= area.Bottom,
                    "The native HWND escaped the work area.");
                var (card, _, body) = Active();
                InsideClient(card);
                Require(body.Text == topic && body.IsReadOnly, "The production fixture changed its full source.");
                if (id == "topic-user")
                {
                    // Both characters belong to the very same logical paragraph.
                    // Extent/line count alone would pass because other paragraphs
                    // already contain explicit CRLFs. The Japanese paragraph is
                    // intentionally wider than the maximally sized body at the
                    // production font; do not artificially narrow this window.
                    // Compare actual caret rows, not a nominal pixel estimate.
                    Phase("Native soft-wrap in the first visible paragraph");
                    var paragraphEnd = body.Text.IndexOf('\r');
                    Require(paragraphEnd > 1 && !body.Text[..paragraphEnd].Contains('\n'),
                        "The soft-wrap fixture needs one uninterrupted first paragraph.");
                    Require(body.VerticalOffset == 0, "The first paragraph is not at the viewport origin.");
                    var presenter = FindPresenter(body);
                    Require(presenter is not null, "The native text viewport is missing.");
                    var viewport = presenter!.TransformToAncestor(body).TransformBounds(new Rect(new Point(), presenter.RenderSize));
                    var firstRect = body.GetRectFromCharacterIndex(0, trailingEdge: false);
                    var lastRect = body.GetRectFromCharacterIndex(paragraphEnd - 1, trailingEdge: true);
                    Require(!firstRect.IsEmpty && !lastRect.IsEmpty && firstRect.Top >= viewport.Top &&
                        lastRect.Bottom <= viewport.Bottom && lastRect.Top > firstRect.Top,
                        $"Soft wrap not visible: first={firstRect}, last={lastRect}, viewport={viewport}.");
                    Phase("Native soft-wrap completed");
                }
                body.ScrollToEnd();
                Layout(id + " native end");
                // Compare both user-facing paper settings on the same retained
                // document before continuing the normal ON layout regressions.
                panels.SetConversationPaperTransparency(false);
                Layout(id + " terminal paper OFF");
                CheckTailInk(window, body, "gypqç", verifyNegativeControl: id == "topic-user",
                    expectedPaperAlpha: 255);
                panels.SetConversationPaperTransparency(true);
                Layout(id + " terminal paper ON");
                CheckTailInk(window, body, "gypqç", verifyNegativeControl: id == "topic-user");
                ExerciseNativeTextHit(body);
            }

            Phase("ShowMessage long");
            Invoke("ShowMessage", "long");
            Layout("long initial");
            var (_, _, arrowBody) = Active();
            Require(arrowBody.Text == longText && arrowBody.ExtentHeight > arrowBody.ViewportHeight,
                "Long fixture did not require a real native scroll viewport.");
            var topBefore = arrowBody.VerticalOffset;
            Invoke("MoveHistory", 1);
            Layout("long down");
            Require(ReferenceEquals(Active().Body, arrowBody) && arrowBody.VerticalOffset > topBefore,
                "Production down arrow advanced the wrong message instead of scrolling its native body.");
            Invoke("MoveHistory", -1);
            Layout("long up");
            Require(Math.Abs(arrowBody.VerticalOffset - topBefore) < .01, "Native up/down was not reversible.");

            var scale = VisualTreeHelper.GetDpi(root).DpiScaleX;
            var width = BubbleLayout.BodyWidth(root.ActualWidth, scale);
            double? x = null;
            foreach (var side in new[] { "Right", "Left" })
            {
                Invoke("RenderHistory", width, (double)root.ActualHeight, Enum.Parse<OverlaySide>(side), scale,
                    VisualTreeHelper.GetDpi(root));
                Layout("Bubble tail side: " + side);
                var (_, frame, body) = Active();
                var origin = frame.TranslatePoint(new Point(0, 0), root).X;
                x ??= origin;
                Require(Math.Abs(origin - x.Value) <= 1 / scale, "The bubble frame moves when only the tail switches sides.");
                Require(ReferenceEquals(body, arrowBody), "The bubble frame change recreated the retained native body.");
            }
            // Continue through the real arrow handler with no selection: this
            // is the failing production path, not merely a direct API jump.
            RequirePhysicalScrollOwner(arrowBody, "History");
            var newer = (RepeatButton)type.GetField("_newer", Flags)!.GetValue(panels)!;
            var steps = 0;
            while (arrowBody.ExtentHeight - arrowBody.ViewportHeight - arrowBody.VerticalOffset > .01)
            {
                Require(++steps <= longText.Length && newer.IsEnabled && arrowBody.SelectionLength == 0,
                    "The long, unselected history did not advance to its end.");
                var before = arrowBody.VerticalOffset;
                Phase($"long unselected arrow {steps}");
                newer.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, newer));
                Layout($"long unselected arrow {steps}");
                Require(ReferenceEquals(Active().Body, arrowBody) && arrowBody.VerticalOffset > before,
                    "The actual arrow must advance the same native history viewport.");
            }
            Require(steps > 0, "The long history did not exercise the actual arrow.");
            Phase($"long unselected arrow reached the native end in {steps} steps");
            CheckTailInk(window, arrowBody, "末尾gypq語", verifyNegativeControl: false);
            arrowBody.ScrollToHome();
            Layout("return to long origin before selection");
            arrowBody.Select(0, 3);
            arrowBody.ScrollToEnd();
            Layout("long terminal");
            var (longCard, _, retainedBody) = Active();
            InsideClient(longCard);
            Require(ReferenceEquals(arrowBody, retainedBody) && retainedBody.SelectionLength == 3 &&
                retainedBody.Text == longText && retainedBody.VerticalOffset > 0 &&
                Math.Abs(retainedBody.VerticalOffset - (retainedBody.ExtentHeight - retainedBody.ViewportHeight)) <= 1 / scale,
                "Native terminal scrolling lost the original Unicode text, selection or final extent.");
            retainedBody.Select(0, 0);
            CheckTailInk(window, retainedBody, "末尾gypq語", verifyNegativeControl: true);
            ExerciseNativeTextHit(retainedBody);

            Phase("history: constrained viewport");
            var room = root.ActualHeight;
            root.GetType().GetMethod("SetClientBudget", Flags)!.Invoke(root, [root.ActualWidth, 220.0]);
            Layout("long constrained client");
            Require(ReferenceEquals(Active().Body, retainedBody) && retainedBody.ViewportHeight > 0 &&
                retainedBody.ViewportHeight < retainedBody.ExtentHeight && root.ActualHeight <= 220.0 + 1 / scale,
                "The smaller layout did not retain the same bounded native document.");
            retainedBody.ScrollToEnd();
            Layout("long constrained terminal");
            InsideClient(Active().Card);
            CheckTailInk(window, retainedBody, "末尾gypq語", verifyNegativeControl: false);
            root.GetType().GetMethod("SetClientBudget", Flags)!.Invoke(root, [root.ActualWidth, room]);
            Layout("restore native client");

            retainedBody.ScrollToHome();
            Layout("history older initial cursor");
            Invoke("MoveHistory", -1);
            Layout("history older document");
            var previous = Active().Body;
            Require(topic.StartsWith(previous.Text, StringComparison.Ordinal) && previous.Text != topic &&
                previous.LineCount == 3 && previous.VerticalOffset <= 1 / scale,
                "Older history did not return as a whole-line preview at its beginning.");
            Button Disclosure()
            {
                var (_, frame, _) = Active();
                var header = (DockPanel)((DockPanel)frame.Child).Children[0];
                return header.Children.OfType<Button>().Single(b =>
                    System.Windows.Automation.AutomationProperties.GetName(b) is "全文を表示" or "折りたたむ");
            }
            void ToggleDisclosure()
            {
                var button = Disclosure();
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Layout("history disclosure");
            }
            RequireDisclosure(Disclosure(), false, "全文を表示");
            ToggleDisclosure();
            RequireDisclosure(Disclosure(), true, "折りたたむ");
            Require(ReferenceEquals(Active().Body, previous) && previous.Text == topic,
                "The same older card should restore all the original text when expanded.");
            // A native resize can perform intermediate layouts before the
            // dispatcher reaches the stable view. None is a page navigation.
            var historyBudgetSetter = root.GetType().GetMethod("SetClientBudget", Flags)!;
            var historyWidth = root.ActualWidth;
            historyBudgetSetter.Invoke(root, [historyWidth, 0.0]);
            window.UpdateLayout();
            historyBudgetSetter.Invoke(root, [historyWidth, room]);
            Layout("restore viewport before display commit");
            Invoke("UpdateHistory", history, new[] { "long" });
            Layout("history refresh after disclosure");
            Require(ReferenceEquals(Active().Body, previous) && previous.Text == topic,
                "A transient empty layout closed the same expanded history page on refresh.");
            CheckTailInkAfterScroll(previous, "gypqç");
            ToggleDisclosure();
            RequireDisclosure(Disclosure(), false, "全文を表示");
            Invoke("SetHistoryPreviewLines", 2);
            Layout("history preview setting");
            Require(Active().Body.LineCount == 2 && Active().Body.Text != topic,
                "Changing the preview preference did not apply to a collapsed history card.");
            ToggleDisclosure();
            Require(Active().Body.Text == topic, "The expanded card did not preserve the full source.");
            // Opening the recent message advances the anchor without changing the
            // other card; shrink enough that it really leaves the viewport.
            Invoke("ShowMessage", "long");
            Layout("history newer document");
            Require(stack.Children.Count == 1, "Returning to the newest reply unexpectedly added earlier cards.");
            Require(Active().Body.Text == longText && Active().Body.VerticalOffset <= 1 / scale,
                "The newer expanded item did not start at its native beginning.");
            Invoke("MoveHistory", -1);
            Layout("revisit older history");
            Require(Active().Body.Text != topic && Active().Body.LineCount == 2,
                "The older expanded card did not re-collapse after leaving the viewport.");
            Invoke("ShowMessage", "long");
            Layout("resume recent history");

            void CheckTailInkAfterScroll(TextBox body, string suffix)
            {
                body.ScrollToEnd();
                Layout("expanded history terminal");
                CheckTailInk(window, body, suffix, verifyNegativeControl: false);
            }

            Phase("SetDraftText and OpenBoth");
            Invoke("SetDraftText", longText);
            Invoke("OpenBoth");
            Layout("draft initial");
            var composer = (FrameworkElement?)type.GetField("_composerBubble", Flags)!.GetValue(panels);
            Require(composer?.IsVisible == true, "Live composer missing.");
            InsideClient(composer!);
            RequirePhysicalScrollOwner(editor, "Draft");
            Require(editor.Text == longText && editor.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden,
                "Composer no longer contains the full original text or gained a width-changing scrollbar.");
            Phase("Draft: attached file names");
            var attachmentList = (ScrollViewer)type.GetField("_draftAttachmentList", Flags)!.GetValue(panels)!;
            var attachmentRows = (StackPanel)attachmentList.Content;
            Require(attachmentList.Visibility == Visibility.Collapsed, "An empty attachment list occupies composer space.");
            string[] draftFiles = ["添付テスト.png", new string('長', 100) + ".jpg", "資料.txt", "四つ目.pdf", "最後.zip"];
            Invoke("SetDraftAttachmentNames", draftFiles, true);
            Invoke("RequestArrange");
            Layout("draft attachments added");
            Require(attachmentList.IsVisible && attachmentList.ActualHeight > 0 &&
                DraftLabels().Select(label => label.Text).SequenceEqual(draftFiles) &&
                DraftLabels().All(label => Equals(label.ToolTip, label.Text)
                    && label.TextTrimming == TextTrimming.CharacterEllipsis),
                "The composer must show the selected file names and preserve long names in tooltips.");
            IEnumerable<TextBlock> DraftLabels() =>
                attachmentRows.Children.Cast<DockPanel>().Select(row => (TextBlock)row.Children[1]);
            InsideClient(attachmentList);
            Require(editor.IsVisible && editor.ActualHeight >= editor.MinHeight && editor.Text == longText,
                "Attachments hid, squeezed or changed the draft.");
            // Force a scrollable attachment viewport, even on a tall monitor.
            var oldAttachmentMaxHeight = attachmentList.MaxHeight;
            attachmentList.MaxHeight = 26;
            try
            {
                owner.Activate();
                Layout("scrollable attachment list without editor focus");
                Require(!window.IsActive && attachmentList.ScrollableHeight > 0,
                    "The attachment-wheel fixture must not rely on active editor focus.");
                var idleTimestamp = type.GetField("_historyIdleSince", Flags)!;
                var beforeAttachmentWheel = idleTimestamp.GetValue(panels);
                var attachmentAnchor = type.GetField("_anchorId", Flags)!;
                var beforeAttachmentAnchor = attachmentAnchor.GetValue(panels);
                var attachmentWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                attachmentRows.RaiseEvent(attachmentWheel);
                Require(!attachmentWheel.Handled && !Equals(beforeAttachmentWheel, idleTimestamp.GetValue(panels)) &&
                    Equals(beforeAttachmentAnchor, attachmentAnchor.GetValue(panels)),
                    "Native attachment scrolling must rearm the clock without scrolling history or consuming the wheel.");
            }
            finally
            {
                attachmentList.MaxHeight = oldAttachmentMaxHeight;
                window.Activate();
                editor.Focus();
                Layout("restore ordinary attachment viewport");
            }
            var firstRemove = (Button)((DockPanel)attachmentRows.Children[0]).Children[0];
            Require(firstRemove.Content is "×" && firstRemove.IsEnabled && firstRemove.Focusable &&
                DockPanel.GetDock(firstRemove) == Dock.Right,
                "Each draft attachment must offer a visible direct removal action.");
            int? removedIndex = null;
            Action<int> onRemove = i => removedIndex = i;
            var removeEvent = type.GetEvent("DraftAttachmentRemovalRequested", Flags)!;
            removeEvent.GetAddMethod(true)!.Invoke(panels, [onRemove]);
            firstRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(removedIndex == 0, "Clicking the removal button did not target its own row.");
            Invoke("SetDraftAttachmentNames", draftFiles, false);
            Require(!firstRemove.IsEnabled, "Attachment removal must be disabled for a locked draft.");
            removedIndex = null;
            firstRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(removedIndex is null, "A locked draft must not request removal.");
            removeEvent.GetRemoveMethod(true)!.Invoke(panels, [onRemove]);
            Invoke("SetDraftAttachmentNames", draftFiles[1..], true);
            Require(DraftLabels().Select(label => label.Text).SequenceEqual(draftFiles[1..]),
                "A removed attachment still appears in the composer.");
            Invoke("SetDraftAttachmentNames", Array.Empty<string>(), true);
            Invoke("RequestArrange");
            Layout("draft attachments cleared");
            Require(attachmentList.Visibility == Visibility.Collapsed && attachmentRows.Children.Count == 0,
                "The attachment list remained after clearing the draft.");
            Phase("Draft: move the caret and scroll to the end");
            editor.CaretIndex = editor.Text.Length;
            editor.ScrollToEnd();
            Layout("draft terminal");
            CheckDraftEnd(editor);
            Phase("Draft: edit and undo at the end");
            const string addition = "追記😀";
            editor.SelectedText = addition;
            editor.CaretIndex = editor.Text.Length;
            Layout("draft after editing");
            Require(editor.Text == longText + addition &&
                Equals(type.GetProperty("DraftText")!.GetValue(panels), editor.Text),
                "The native edit did not preserve the full draft and notify the application.");
            CheckDraftEnd(editor);
            editor.Undo();
            Layout("draft after undo");
            Require(editor.Text == longText && Equals(type.GetProperty("DraftText")!.GetValue(panels), longText),
                "Undo did not restore the full draft.");
            Phase("Native Markdown history and original view");
            Invoke("CloseComposer");
            const string safeLink = "[確認](https://example.invalid/a)";
            const string inertImage = "![画像](https://example.invalid/image.png)";
            const string inertMarkup = "<script>example</script>";
            var markdown = "# 日本語の見出し 😀\r\n\r\n" +
                "- **太字**・*強調*・`inline`\r\n- " + safeLink + " と " + inertImage + "\r\n\r\n" +
                "> 引用 " + inertMarkup + "\r\n\r\n" +
                "```txt\r\n" + string.Concat(Enumerable.Repeat("ABC123日本語😀", 80)) + "\r\n```\r\n\r\n" +
                string.Join("\r\n\r\n", Enumerable.Repeat("日本語の長文を狭い会話窓でも読めます。", 26)) +
                "\r\n\r\n書式の末尾語";
            Invoke("UpdateHistory", new[]
            {
                new ChatMessage(4, "rich", "assistant", markdown, null, DateTimeOffset.UnixEpoch),
                new ChatMessage(5, "after-rich", "assistant", "次の発言", null, DateTimeOffset.UnixEpoch)
            }, new[] { "rich" });
            ShowFixture("rich");
            Layout("rich history");
            (DockPanel Card, DockPanel Content) ActiveContent()
            {
                var card = ActiveCard();
                return (card, (DockPanel)((Border)card.Children[1]).Child);
            }
            Button HistoryButton(string name) => ((DockPanel)ActiveContent().Content.Children[0]).Children
                .OfType<Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name);
            void ClickHistoryButton(string name)
            {
                var button = HistoryButton(name);
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                Layout(name);
            }
            var headerNames = new[] { "この回答を既読にする", "原文を表示", "折りたたむ", "ブックマークに追加", "この発言の全文をコピー" };
            void CheckHistoryHeader(string[] expected)
            {
                var header = (DockPanel)ActiveContent().Content.Children[0];
                var names = header.Children.OfType<Button>()
                    .Where(button => button.IsVisible)
                    .OrderBy(button => button.TranslatePoint(new Point(0, 0), header).X)
                    .Select(button => System.Windows.Automation.AutomationProperties.GetName(button))
                    .ToArray();
                Require(names.SequenceEqual(expected), "History header actions were not in the expected visual order.");
            }
            CheckHistoryHeader(headerNames);
            var rich = ActiveContent().Content.Children[1] as RichTextBox;
            Require(rich is { IsReadOnly: true, IsDocumentEnabled: true },
                "Markdown with a web link did not open in a read-only link-enabled document.");
            RichTextBox formatted = rich!;
            Require(formatted.Document.Blocks.FirstBlock is Paragraph first && first.FontWeight == FontWeights.Bold,
                "The Markdown heading was not rendered as a native heading.");
            Require(formatted.Document.Blocks.OfType<System.Windows.Documents.List>().Count() == 1,
                "The Markdown list was not rendered with native list structure.");
            var shown = new TextRange(formatted.Document.ContentStart, formatted.Document.ContentEnd).Text;
            Require(shown.Contains("確認 と ", StringComparison.Ordinal) && !shown.Contains(safeLink, StringComparison.Ordinal) &&
                shown.Contains(inertImage, StringComparison.Ordinal) &&
                shown.Contains(inertMarkup, StringComparison.Ordinal) && shown.Contains("書式の末尾語", StringComparison.Ordinal),
                "The native Markdown contained missing or activated external syntax.");
            var opened = new List<Uri>();
            var linkOnly = HistoryMarkdown.TryCreateDocument(safeLink, out var hasLinks, opened.Add);
            Require(linkOnly is not null && hasLinks && opened.Count == 0,
                "A link-only message did not render, or rendered with a browser side effect.");
            var inline = ((Paragraph)linkOnly!.Blocks.FirstBlock!).Inlines.OfType<Hyperlink>().Single();
            Require(inline.Inlines.OfType<Run>().Single().Text == "確認" &&
                inline.Foreground is SolidColorBrush brush && brush.Color == Color.FromRgb(0x10, 0x47, 0x86) &&
                inline.TextDecorations.Count > 0 && inline.NavigateUri is null &&
                Equals(inline.ToolTip, "https://example.invalid/a"),
                "A named link did not preserve its label, approved appearance, or safe hover target.");
            inline.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, inline));
            Require(opened.Count == 1 && opened[0].AbsoluteUri == "https://example.invalid/a",
                "An explicit link activation did not dispatch the exact web destination once.");
            foreach (var inert in new[] { inertImage, "[local](file:///C:/test.txt)", "[script](javascript:alert)",
                "[relative](/settings)", "[credentials](https://user@example.invalid/)", "<mailto:sample@example.invalid>" })
            {
                var document = HistoryMarkdown.TryCreateDocument(inert, out var inertHasLinks, opened.Add);
                Require(document is null && !inertHasLinks && opened.Count == 1,
                    "An unsupported link or image was not kept as plain source.");
            }
            var http = HistoryMarkdown.TryCreateDocument("<http://example.invalid/a>", out var httpLink, opened.Add);
            Require(http is not null && httpLink && opened.Count == 1, "A valid HTTP autolink did not render inertly.");
            ClickHistoryButton("原文を表示");
            Require(Active().Body.Text == markdown, "The original view lost Markdown syntax or text.");
            ClickHistoryButton("書式付きで表示");
            Require(ReferenceEquals(ActiveContent().Content.Children[1], formatted),
                "A format toggle replaced the retained native document.");
            // Recreating the card after read-state changes must not be required
            // to hide the read action, or to retain the order of the others.
            Invoke("UpdateHistory", new[]
            {
                new ChatMessage(4, "rich", "assistant", markdown, null, DateTimeOffset.UnixEpoch),
                new ChatMessage(5, "after-rich", "assistant", "次の発言", null, DateTimeOffset.UnixEpoch)
            }, Array.Empty<string>());
            Layout("Markdown read-state controls");
            Require(ReferenceEquals(ActiveContent().Content.Children[1], formatted),
                "Changing unread state replaced the native document.");
            CheckHistoryHeader(headerNames[1..]);
            // A tall desktop can fit the entire formatted fixture. Use the same
            // production client constraint as the plain-history regression, so
            // this check exercises overflow regardless of monitor height.
            var markdownClient = root.RenderSize;
            const double markdownHeight = 300.0;
            historyBudgetSetter.Invoke(root, [markdownClient.Width, markdownHeight]);
            Layout("Markdown constrained client");
            InsideClient(ActiveContent().Card);
            Require(ReferenceEquals(ActiveContent().Content.Children[1], formatted) &&
                root.ActualHeight <= markdownHeight + 1 / scale,
                "The Markdown card was not retained in the constrained client.");
            RequirePhysicalScrollOwner(formatted, "Markdown history");
            Console.WriteLine(FormattableString.Invariant(
                $"TRACE conversation layout: Markdown constrained viewport={formatted.ViewportHeight:F2}, extent={formatted.ExtentHeight:F2}, offset={formatted.VerticalOffset:F2}"));
            Require(formatted.ViewportHeight > 0 && formatted.ExtentHeight - formatted.ViewportHeight > 1 / scale,
                "The long Markdown did not expose a native scroll range in the constrained client.");
            var markdownNext = (RepeatButton)type.GetField("_newer", Flags)!.GetValue(panels)!;
            void ClickArrow(RepeatButton arrow, bool newPress = true)
            {
                Require(arrow.IsEnabled, "The requested production navigation arrow must be enabled.");
                if (newPress)
                {
                    // A physical new press starts a fresh gesture. Raising only
                    // Click models an auto-repeat of the same press, not the
                    // next independent operation after a window-stage change.
                    var gesture = type.GetField("_verticalButtonStageGesture", Flags)!;
                    var before = (long)gesture.GetValue(panels)!;
                    arrow.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                    Require((long)gesture.GetValue(panels)! == before + 1,
                        "The production arrow did not receive the synthetic fresh press.");
                }
                arrow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, arrow));
                Layout("history arrow");
            }
            for (int i = 0; i < 250 && formatted.ExtentHeight - formatted.ViewportHeight - formatted.VerticalOffset > .01; i++)
            {
                var before = formatted.VerticalOffset;
                ClickArrow(markdownNext);
                Require(ReferenceEquals(ActiveContent().Content.Children[1], formatted) &&
                    formatted.VerticalOffset > before,
                    "The arrow failed to advance the same formatted message before its body tail.");
            }
            var richViewport = FindPresenter(formatted)!;
            var richView = richViewport.TransformToAncestor(formatted)
                .TransformBounds(new Rect(new Point(), richViewport.RenderSize));
            var endRect = formatted.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)
                .GetCharacterRect(LogicalDirection.Backward);
            var dip = 1 / VisualTreeHelper.GetDpi(formatted).DpiScaleY;
            Require(formatted.VerticalOffset > 0 && formatted.ExtentHeight - formatted.ViewportHeight - formatted.VerticalOffset <= dip &&
                !endRect.IsEmpty && endRect.Top >= richView.Top - dip && endRect.Bottom <= richView.Bottom + dip,
                "The last formatted row was not visible at the native scroll tail.");
            ClickArrow(markdownNext);
            Require(Active().Body.Text == "次の発言", "The arrow at the native Markdown tail did not move to the next message.");
            var older = (RepeatButton)type.GetField("_older", Flags)!.GetValue(panels)!;
            var markdownAnchor = type.GetField("_anchorId", Flags)!;
            var markdownPin = type.GetField("_pinnedHistoryAnchor", Flags)!;
            var composerOpen = type.GetProperty("ComposerOpen")!;
            var historyOpen = type.GetProperty("HistoryOpen")!;
            var draftDestination = type.GetProperty("DraftDestination")!;
            var originalDraft = editor.Text;
            var originalDestination = draftDestination.GetValue(panels);
            var nextCard = ActiveCard();
            Require(!(bool)composerOpen.GetValue(panels)! &&
                Equals(markdownAnchor.GetValue(panels), "after-rich") &&
                Equals(markdownPin.GetValue(panels), "after-rich"),
                "The Markdown return fixture must begin at the following card, with only history open.");
            // The current vertical-window contract makes the first Up a
            // window-stage operation, not message navigation. The old test
            // asserted the final card immediately after that first operation.
            ClickArrow(older);
            void RequireInputStage(string stage)
            {
                Require((bool)composerOpen.GetValue(panels)! && (bool)historyOpen.GetValue(panels)! &&
                    Equals(markdownAnchor.GetValue(panels), "after-rich") &&
                    Equals(markdownPin.GetValue(panels), "after-rich") &&
                    ReferenceEquals(ActiveCard(), nextCard) && Active().Body.Text == "次の発言" &&
                    editor.Text == originalDraft && Equals(draftDestination.GetValue(panels), originalDestination),
                    "The input-open stage must preserve the actual following card, input draft and destination: " + stage);
            }
            RequireInputStage("first Up");
            Console.WriteLine($"INFORMATION Markdown return first Up: composerOpen={composerOpen.GetValue(panels)}, " +
                $"anchor={markdownAnchor.GetValue(panels)}, pin={markdownPin.GetValue(panels)}, " +
                $"body={Active().Body.Text}, rootHeight={root.ActualHeight:F2}, " +
                $"historyMaximum={type.GetField("_historyMaximum", Flags)!.GetValue(panels)}");
            ClickArrow(older, newPress: false);
            RequireInputStage("held Up repeat");
            // A released and pressed arrow is the next independent operation.
            // The previous stage checks also fail if Up incorrectly skips input
            // and the returned-card check fails if this press is omitted.
            ClickArrow(older);
            var returnedCard = ActiveContent();
            var returnedBody = returnedCard.Content.Children[1] as TextBox;
            var returnedText = returnedBody?.Text;
            var returnedPrefix = returnedText is not null && markdown.StartsWith(returnedText, StringComparison.Ordinal);
            var historyCards = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
            var returnedId = historyCards.Keys.Cast<string>().FirstOrDefault(key =>
                ReferenceEquals(historyCards[key]?.GetType().GetProperty("Card")?.GetValue(historyCards[key]), returnedCard.Card));
            var displayIds = (HashSet<string>)type.GetField("_displayedHistory", Flags)!.GetValue(panels)!;
            var presentation = (HistoryPresentation)type.GetField("_historyPresentation", Flags)!.GetValue(panels)!;
            var returnedDiagnostic = $"id={returnedId ?? "<none>"}, anchor={type.GetField("_anchorId", Flags)!.GetValue(panels)}, " +
                $"pin={type.GetField("_pinnedHistoryAnchor", Flags)!.GetValue(panels)}, displayed={string.Join(",", displayIds)}, " +
                $"policyCollapsed={presentation.IsCollapsed("rich")}, bodyType={returnedCard.Content.Children[1].GetType().Name}, " +
                $"bodyLength={returnedText?.Length ?? -1}, sourceLength={markdown.Length}, prefix={returnedPrefix}, " +
                $"protectedOldest={presentation.OldestProtectedId}, rootHeight={root.ActualHeight:F2}, " +
                $"historyMaximum={type.GetField("_historyMaximum", Flags)!.GetValue(panels)}";
            Require(returnedId == "rich" && Equals(markdownAnchor.GetValue(panels), "rich") &&
                Equals(markdownPin.GetValue(panels), "rich") && displayIds.Contains("rich") && presentation.IsCollapsed("rich") &&
                returnedText is { Length: > 0 } && returnedText != markdown && returnedPrefix &&
                returnedBody!.VerticalOffset <= 1 / scale &&
                (bool)composerOpen.GetValue(panels)! && (bool)historyOpen.GetValue(panels)! &&
                editor.Text == originalDraft && Equals(draftDestination.GetValue(panels), originalDestination),
                "Returning to the old Markdown card did not preserve its plain collapsed preview: " + returnedDiagnostic);
            RequireDisclosure(HistoryButton("全文を表示"), false, "全文を表示");
            Console.WriteLine("INFORMATION Markdown return fresh Up: " + returnedDiagnostic);
            Console.WriteLine("PASS Markdown return: first Up opens input, held Up stays, fresh Up restores the old plain preview");
            Invoke("CloseComposer");
            historyBudgetSetter.Invoke(root, [markdownClient.Width, markdownClient.Height]);
            Layout("restore Markdown client");

            Phase("Markdown source view lifetime");
            void ShowFormattedHistory(string stage)
            {
                // In this fixture the same document must stay offered at
                // both its formatted and raw heights. Navigation away is
                // tested independently below with the ordinary ShowMessage.
                ShowFixture("rich");
                Layout(stage);
                Require(ActiveContent().Content.Children[1] is RichTextBox,
                    "Returning to an expanded Markdown card did not restore its default formatted view.");
            }
            ShowFormattedHistory("initial formatted view");
            var sourceCard = ActiveCard();
            var sourceSet = (HashSet<string>)type.GetField("_historySourceViews", Flags)!.GetValue(panels)!;
            void TraceSourceView(string stage)
            {
                var content = (DockPanel)((Border)sourceCard.Children[1]).Child;
                Console.WriteLine($"DEBUG Markdown source {stage}: selected={sourceSet.Contains("rich")}, " +
                    $"offered={fixtureHistory.Offers(sourceCard)}, visible={sourceCard.IsVisible}, " +
                    $"body={content.Children[1].GetType().Name}");
            }
            ClickHistoryButton("原文を表示");
            TraceSourceView("after click");
            Require(ReferenceEquals(ActiveCard(), sourceCard) && Active().Body.Text == markdown,
                "The test document must be active in source view before the transient layout.");
            historyBudgetSetter.Invoke(root, [markdownClient.Width, 0.0]);
            window.UpdateLayout();
            TraceSourceView("zero budget before commit");
            historyBudgetSetter.Invoke(root, [markdownClient.Width, markdownClient.Height]);
            Layout("source view after intermediate relayout");
            TraceSourceView("restored");
            Require(ReferenceEquals(ActiveCard(), sourceCard) && Active().Body.Text == markdown,
                "Intermediate layout reset the visible card's source view.");
            Invoke("HideSurfaces");
            Layout("hide conversation");
            ShowFormattedHistory("reopen conversation");
            ClickHistoryButton("原文を表示");
            Invoke("ShowMessage", "after-rich");
            Layout("leave the source card");
            Require(Active().Body.Text == "次の発言", "The source card did not leave the visible history.");
            ShowFormattedHistory("revisit the source card");
            Console.WriteLine("PASS Markdown history: source view lifetime");

            Phase("Unread placement, history wheel and composer shortcut");
            Invoke("HideSurfaces");
            Invoke("SetDraftText", "保存していた下書き");
            Invoke("UpdateHistory", new[]
            {
                new ChatMessage(11, "read-before", "assistant", "前に読んだ", null, DateTimeOffset.UnixEpoch),
                new ChatMessage(12, "oldest-new", "assistant", "最初の新着", null, DateTimeOffset.UnixEpoch),
                new ChatMessage(13, "between", "assistant", "間の既読", null, DateTimeOffset.UnixEpoch),
                new ChatMessage(14, "newest-new", "assistant", "次の新着", null, DateTimeOffset.UnixEpoch)
            }, new[] { "oldest-new", "newest-new" });
            Invoke("ShowMessage", "read-before");
            Layout("passive history show");
            Require(!explicitlyRead.Overlaps(new[] { "oldest-new", "newest-new" }),
                "A passive receive marked a new answer read.");
            var offered = stack.GetType().GetMethod("Offers", Flags)!;
            int OfferedCount() => stack.Children.Cast<UIElement>().Count(card =>
                (bool)offered.Invoke(stack, [card])!);
            var mayRetain = OfferedCount() == 4;
            Invoke("OpenUnreadMessage", "oldest-new");
            Layout("jump to unread without marking it read");
            Require(!explicitlyRead.Overlaps(new[] { "oldest-new", "newest-new" }),
                "The unread shortcut is navigation only and must not acknowledge what it shows.");
            var anchor = type.GetField("_anchorId", Flags)!;
            var start = anchor.GetValue(panels);
            Require(mayRetain ? Equals(start, "read-before") :
                Equals(start, "read-before") || Equals(start, "oldest-new"),
                "Unread placement needlessly discarded the previously visible prefix or missed the oldest unread.");
            var composerShortcut = (Button)type.GetProperty("HistoryComposerButton")!.GetValue(panels)!;
            var navigation = (System.Windows.Controls.Primitives.UniformGrid)composerShortcut.Parent;
            Require(navigation.Children.Cast<UIElement>().SequenceEqual(new UIElement[]
            {
                (UIElement)type.GetField("_older", Flags)!.GetValue(panels)!,
                (UIElement)type.GetField("_newer", Flags)!.GetValue(panels)!,
                (UIElement)type.GetField("_historyMode", Flags)!.GetValue(panels)!,
                (UIElement)type.GetField("_bookmarkMode", Flags)!.GetValue(panels)!,
                composerShortcut
            }), "The bottom navigation must put the display toggle between the arrows and composer shortcut.");
            var positionBeforeInput = anchor.GetValue(panels);
            Point[] ControlPositions() => navigation.Children.Cast<UIElement>()
                .Select(button => button.TranslatePoint(new Point(), root)).ToArray();
            var positions = ControlPositions();
            var navWidth = navigation.ActualWidth;
            bool NavigationUnmoved() => Math.Abs(navigation.ActualWidth - navWidth) < 0.1 &&
                ControlPositions().Zip(positions).All(pair => Math.Abs(pair.First.X - pair.Second.X) < 0.1);
            Require(composerShortcut.IsVisible && composerShortcut.IsEnabled && composerShortcut.Opacity == 1 &&
                System.Windows.Automation.AutomationProperties.GetName(composerShortcut) == "話しかける",
                "The bottom navigation did not expose the composer shortcut.");
            composerShortcut.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, composerShortcut));
            Layout("composer shortcut");
            Require(composerShortcut.IsVisible && !composerShortcut.IsEnabled && composerShortcut.Opacity < 1 &&
                NavigationUnmoved() && editor.IsVisible && editor.Text == "保存していた下書き" &&
                Equals(anchor.GetValue(panels), positionBeforeInput),
                "Opening the composer moved navigation, failed to disable the shortcut, or lost history position or draft.");
            Invoke("CloseComposer");
            Layout("history-only after closing composer");
            Require(composerShortcut.IsVisible && composerShortcut.IsEnabled && composerShortcut.Opacity == 1 &&
                NavigationUnmoved(), "Closing the composer did not restore the shortcut in the same position.");
            var oldAnchor = anchor.GetValue(panels);
            Invoke("ScrollHistoryWheel", -120);
            Layout("wheel moves contiguous card range");
            Require(!Equals(oldAnchor, anchor.GetValue(panels)), "The wheel did not advance to newer history.");

            Invoke("HideSurfaces");
            // The shared-page case needs both complete cards to fit. Keep
            // the oversized body for the sole-card scroll check below.
            var sharedBody = string.Join("\r\n", Enumerable.Repeat("履歴の操作を確かめる行。", 12));
            Invoke("UpdateHistory", new[]
            {
                new ChatMessage(21, "short-before-long", "assistant", "短い前の発言", null, DateTimeOffset.UnixEpoch),
                new ChatMessage(22, "shared-long", "assistant", sharedBody, null, DateTimeOffset.UnixEpoch)
            }, Array.Empty<string>());
            Invoke("ShowMessage", "shared-long");
            Layout("expand long wheel fixture");
            Invoke("ShowMessage", "short-before-long");
            Layout("short card above long wheel fixture");
            var sharedCards = OfferedCount();
            var sharedHeight = stack.ActualHeight;
            Require(sharedCards == 2 && Active().Body.Text == "短い前の発言",
                FormattableString.Invariant($"The wheel-priority fixture did not offer both history cards in order (offered={sharedCards}, history height={sharedHeight:F1})."));
            Invoke("ScrollHistoryWheel", -120);
            Layout("wheel exposes the long card before scrolling its text");
            Require(Equals(anchor.GetValue(panels), "shared-long") && Active().Body.Text == sharedBody &&
                Active().Body.VerticalOffset <= .01,
                "Shared history consumed the wheel in a body instead of moving its cards.");
            Invoke("ScrollHistoryWheel", 120);
            Layout("wheel reverses at the start of the sole long card");
            Require(Equals(anchor.GetValue(panels), "short-before-long"),
                "The reverse direction could not return to the previous card.");

            Invoke("HideSurfaces");
            explicitlyRead.Clear();
            Invoke("UpdateHistory", new[]
            {
                new ChatMessage(15, "clipped-first", "assistant", longText, null, DateTimeOffset.UnixEpoch),
                new ChatMessage(16, "clipped-later", "assistant", "次の未読", null, DateTimeOffset.UnixEpoch)
            }, new[] { "clipped-first", "clipped-later" });
            Invoke("OpenUnreadMessage", "clipped-first");
            Layout("long unread starts at the beginning");
            var longUnread = Active().Body;
            Require(longUnread.Text == longText && longUnread.VerticalOffset <= .01 && OfferedCount() == 1 &&
                !explicitlyRead.Contains("clipped-later"), "The hidden newer card was offered or read.");
            Invoke("ScrollHistoryWheel", -120);
            Layout("sole history body scrolls");
            Require(ReferenceEquals(Active().Body, longUnread) && longUnread.VerticalOffset > .01,
                "A single expanded long card could not be read with the wheel.");
            Console.WriteLine("PASS history wheel: shared-card navigation and single-card scrolling");

            Phase("Threaded drafts, movement and retained native history");
            Invoke("HideSurfaces");
            explicitlyRead.Clear();
            var topicA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
            var topicB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
            var threadA = new ChatMessage(100, "thread-a", "assistant", "話題A", null, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicA, 1), ThreadTitle = "話題A" };
            var threadB = new ChatMessage(101, "thread-b", "assistant", "話題B", null, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicB, 1), ThreadTitle = "話題B" };
            var companionA = threadA with { Id = "thread-a-second", Sequence = 110,
                Thread = new ThreadMembership(topicA, 2) };
            var companionB = threadB with { Id = "thread-b-second", Sequence = 111,
                Thread = new ThreadMembership(topicB, 2) };
            // Exercise the same WPF hit/preview boundary as a physical list
            // click. Do not call ActivateHistoryCard directly or dispatch the
            // inner Button action as if it were the pointer interaction.
            HistoryCardClickTracker.Target CurrentGesture(string id)
            {
                var cards = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
                var card = cards[id] ?? throw new LayoutCheckFailure("Thread entry fixture card missing: " + id);
                return (HistoryCardClickTracker.Target)card.GetType().GetProperty("Gesture")!.GetValue(card)!;
            }
            void ClickListSurface(string id, string? expectedThread, bool title)
            {
                var target = CurrentGesture(id);
                Require(target.IsOffered() && target.GroupedThread() == expectedThread,
                    "The actual list target must be offered and identify only its canonical thread: " + id);
                Point position;
                if (title)
                {
                    Require(target.Title.IsVisible && target.Title.ActualWidth > 0, "The real title must be hittable.");
                    position = target.Title.TranslatePoint(new Point(target.Title.ActualWidth / 2, target.Title.ActualHeight / 2), target.Bubble);
                }
                else
                {
                    var cards = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
                    var card = cards[id]!;
                    var body = (TextBox)card.GetType().GetProperty("Body")!.GetValue(card)!;
                    var rect = body.GetRectFromCharacterIndex(1);
                    position = body.TranslatePoint(new Point(rect.Left + Math.Max(.5, rect.Width / 2), rect.Top + rect.Height / 2),
                        target.Bubble);
                }
                var source = target.Bubble.InputHitTest(position);
                var expected = title ? HistoryCardClickTracker.Region.BookmarkAndOrdinary : HistoryCardClickTracker.Region.BookmarkText;
                Require(source is not null && HistoryCardClickTracker.Classify(target, source, position) == expected,
                    "The actual list glyph must be a non-icon pointer surface: " + id);
                var tracker = (HistoryCardClickTracker)type.GetField("_historyCardClicks", Flags)!.GetValue(panels)!;
                Invoke("RecordCardPointerInput", false, tracker.ContinuesPending(source, MouseButton.Left, 1, ModifierKeys.None, _ => position));
                var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                tracker.PreviewPress(target, press, source, position, 1, ModifierKeys.None);
                Require(press.Handled == title, "A title uses the shared gesture; first body press preserves native selection.");
                tracker.Release(target, source, position, ModifierKeys.None);
                Require(type.GetField("_openedThread", Flags)!.GetValue(panels) is null,
                    "Competing first click must still await the OS double-click decision.");
                tracker.FlushSingle();
            }

            // Negative control: a legacy/unassigned card is not a thread.
            var loose = new ChatMessage(99, "loose-before-singleton", "assistant", "無所属の発言", null, DateTimeOffset.UnixEpoch);
            Invoke("UpdateHistory", new[] { loose }, Array.Empty<string>());
            Invoke("ShowMessage", loose.Id);
            Layout("unassigned list body is offered");
            var looseDestination = type.GetProperty("DraftDestination")!.GetValue(panels);
            ClickListSurface(loose.Id, null, title: false);
            Layout("unassigned body preserves ordinary card behavior");
            Require(type.GetField("_openedThread", Flags)!.GetValue(panels) is null &&
                type.GetField("_detailEndAnchor", Flags)!.GetValue(panels) is null &&
                Equals(type.GetProperty("DraftDestination")!.GetValue(panels), looseDestination),
                "Unassigned body must not fabricate a thread, cursor, or destination.");

            Invoke("UpdateHistory", new[] { threadA }, new[] { threadA.Id });
            Invoke("OpenUnreadMessage", threadA.Id);
            Layout("a singleton is one real threaded card in the grouped list");
            var singletonCard = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
            var singleton = singletonCard[threadA.Id]!;
            var singletonTitle = (Button)singleton.GetType().GetProperty("HeaderAction")!.GetValue(singleton)!;
            Require(singletonTitle.IsVisible && singletonTitle.Content is TextBlock { Text: "話題A" } &&
                !explicitlyRead.Contains(threadA.Id),
                "A singleton must show its thread title without being marked read on passive display.");
            foreach (var title in new[] { false, true })
            {
                ClickListSurface(threadA.Id, topicA, title);
                Layout(title ? "singleton title opens its real detail" : "singleton body opens its real detail");
                Require(Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicA) &&
                    Equals(type.GetField("_detailEndAnchor", Flags)!.GetValue(panels), threadA.Id) &&
                    OfferedHistory().SequenceEqual([threadA.Id]) &&
                    type.GetProperty("DraftDestination")!.GetValue(panels) is ThreadDestination
                        { StartNew: false } destination && destination.ThreadId == topicA &&
                    !(bool)type.GetProperty("BookmarkViewOpen", Flags)!.GetValue(panels)!,
                    "Both singleton surfaces must open the existing detail, its clicked message and matching destination, not a filter.");
                var returnFromSingleton = HistoryButton("スレッド一覧に戻る");
                returnFromSingleton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, returnFromSingleton));
                Layout("return to the original singleton card");
                Require(type.GetField("_openedThread", Flags)!.GetValue(panels) is null &&
                    type.GetField("_detailEndAnchor", Flags)!.GetValue(panels) is null &&
                    Equals(anchor.GetValue(panels), threadA.Id), "Returning restores the singleton list position and releases its detail cursor.");
            }
            explicitlyRead.Clear();
            Invoke("UpdateHistory", new[] { threadA, threadB, companionA, companionB }, new[] { threadA.Id });
            Invoke("OpenUnreadMessage", threadA.Id);
            Layout("jump to a threaded unread preview");
            Require(!explicitlyRead.Contains(threadA.Id) &&
                type.GetField("_openedThread", Flags)!.GetValue(panels) is null,
                "The grouped unread shortcut must neither enter the thread nor mark its preview read.");
            var threadPreview = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
            var previewCard = threadPreview[threadA.Id]!;
            var previewTitleButton = (Button)previewCard.GetType().GetProperty("HeaderAction")!.GetValue(previewCard)!;
            Require(previewTitleButton.IsVisible && previewTitleButton.Content is TextBlock { Text: "話題A" },
                "Promoting a singleton must display its title in the grouped unread preview's title button.");
            Invoke("OpenBoth");
            Layout("grouped thread list");
            var setDraft = type.GetMethod("SetDraftText")!;
            setDraft.Invoke(panels, [""]);
            var modeToggle = (Button)type.GetField("_historyMode", Flags)!.GetValue(panels)!;
            var composerTitle = (Button)type.GetField("_composerTitle", Flags)!.GetValue(panels)!;
            var leadingAction = (Button)type.GetField("_composerLeadingAction", Flags)!.GetValue(panels)!;
            var composerTitleText = (TextBlock)composerTitle.Content;
            Require(composerTitleText.Opacity < 1,
                "An unfixed composer must render its title text faintly.");
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            ThreadDestination Destination() => (ThreadDestination)type.GetProperty("DraftDestination")!.GetValue(panels)!;
            bool checkedSummaryPaperToggle = false;
            void OpenBySummary(string id)
            {
                anchor.SetValue(panels, "thread:" + id);
                Invoke("Arrange");
                Layout("render the thread summary");
                var dictionary = (System.Collections.IDictionary)type.GetField("_threadCards", Flags)!.GetValue(panels)!;
                var pair = dictionary["thread:" + id]!;
                var frame = (Border)pair.GetType().GetField("Item1")!.GetValue(pair)!;
                var open = (Button)frame.Child;
                if (!checkedSummaryPaperToggle)
                {
                    RequirePaperBrush(frame.Background, 0xFFF7E5, "Live summary");
                    var brush = frame.Background;
                    panels.SetConversationPaperTransparency(false);
                    RequirePaperBrush(frame.Background, 0xFFF7E5, "Live summary OFF", 255);
                    Require(ReferenceEquals(brush, frame.Background) && open.Background is SolidColorBrush { Color.A: 0 },
                        "Retained summary must repaint its one background without replacing the action.");
                    panels.SetConversationPaperTransparency(true);
                    RequirePaperBrush(frame.Background, 0xFFF7E5, "Live summary ON");
                    checkedSummaryPaperToggle = true;
                }
                var row = (DockPanel)open.Content;
                Require(row.Children[0] is TextBlock arrow && arrow.Text == "›" &&
                    DockPanel.GetDock(arrow) == Dock.Right, "Thread summary must indicate rightward navigation.");
                Click(open);
                Layout("open detail inside the same window");
            }
            OpenBySummary(topicA);
            Require(explicitlyRead.Contains(threadA.Id), "An explicitly opened thread did not acknowledge its visible unread card.");
            var historyBack = HistoryButton("スレッド一覧に戻る");
            Require(historyBack.IsVisible && Equals(historyBack.Content, "‹") && DockPanel.GetDock(historyBack) == Dock.Left,
                "A conversation card inside its thread must offer a leftward return.");
            Click(historyBack);
            Layout("return from the card header");
            Require(type.GetField("_openedThread", Flags)!.GetValue(panels) is null &&
                Equals(anchor.GetValue(panels), "thread:" + topicA) && Destination().StartNew,
                "Card return must restore the list position and unfix the empty reply.");
            OpenBySummary(topicA);
            Require(Destination().ThreadId == topicA && !Destination().StartNew,
                "Opening an existing thread must select it without requiring a second click.");
            Click(composerTitle);
            Layout("composer title returns to the thread list");
            Require(type.GetField("_openedThread", Flags)!.GetValue(panels) is null && Destination().StartNew &&
                Equals(leadingAction.Content, "↪") && composerTitleText.Opacity < 1,
                "The composer title must unfix an empty reply on return to the list.");
            Click(leadingAction);
            Require(!Destination().StartNew, "The leading icon must still fix the visible candidate.");
            Click(leadingAction);
            Require(Destination().StartNew, "The leading icon must still allow an explicit new message.");
            Invoke("UpdateHistory", new[] { threadA, companionA }, Array.Empty<string>());
            void LayoutReplyCandidate(string stage)
            {
                // Arrange and the subsequent observation of the laid-out
                // history rows are separate dispatcher callbacks.
                Layout(stage);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
            string ReplyCandidateDetails() =>
                $"Title='{composerTitleText.Text}', opacity={composerTitleText.Opacity}, " +
                $"visible candidate={Invoke("VisibleThreadCandidate") ?? "<none>"}, " +
                $"anchor={anchor.GetValue(panels)}, new={Destination().StartNew}.";
            LayoutReplyCandidate("read-only summary is a visible reply candidate");
            Require(composerTitleText.Text == "話題A" && composerTitleText.Opacity < 1 && Destination().StartNew,
                "An already-read summary must supply the unfixed title. " + ReplyCandidateDetails());
            Click(composerTitle);
            Layout("composer title opens the named thread");
            Require(Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicA) && Destination().ThreadId == topicA,
                "The composer title in the list must open the named thread.");
            editor.Text = "Aへの下書き";
            Layout("draft in A");
            Require(Destination().ThreadId == topicA && leadingAction.IsVisible && Equals(leadingAction.Content, "‹") &&
                composerTitleText.Text == "話題A" && composerTitle.Opacity == 1 &&
                ReferenceEquals(leadingAction.Parent, composerTitle.Parent) &&
                leadingAction.TranslatePoint(new Point(), root).X < composerTitle.TranslatePoint(new Point(), root).X,
                "Reply was not routed to A or its detail close control was not left of the title.");
            var incoming = new ChatMessage(102, "incoming-b", "assistant", "Bへの新着", "request-b", DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicB, 2), ThreadTitle = "話題B" };
            Invoke("UpdateHistory", new[] { threadA, threadB, companionA, incoming }, new[] { incoming.Id });
            Invoke("ShowMessage", incoming.Id);
            Layout("B arrives while writing in A");
            Require(Destination().ThreadId == topicA && editor.Text == "Aへの下書き",
                "Incoming B silently changed the active draft.");
            (TextBlock Metadata, Button Title) RequireHistoryHeaderTargets(DockPanel header, string expectedTitle, Button? leading)
            {
                var heading = header.Children.OfType<DockPanel>().Single();
                var metadata = heading.Children.OfType<TextBlock>().Single();
                var titleButton = heading.Children.OfType<Button>().Single();
                var title = (TextBlock)titleButton.Content;
                var metadataX = metadata.TranslatePoint(new Point(), header).X;
                var expectedX = leading is null ? 0 :
                    leading.TranslatePoint(new Point(leading.ActualWidth + leading.Margin.Right, 0), header).X;
                Require(Math.Abs(metadataX - expectedX) <= 1 && metadata.TextAlignment == TextAlignment.Left,
                    $"History speaker and time must start at the left edge after any leading icon: {metadataX} vs {expectedX}.");
                Require(title.Text == expectedTitle && title.ClipToBounds && title.TextTrimming == TextTrimming.CharacterEllipsis,
                    "Only the thread name should be in the clipped title action.");
                var bubble = ActiveContent().Card;
                var cards = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
                var entry = cards.Values.Cast<object>().Single(card =>
                    ReferenceEquals(card.GetType().GetProperty("Card")!.GetValue(card), bubble));
                var target = (HistoryCardClickTracker.Target)entry.GetType().GetProperty("Gesture")!.GetValue(entry)!;
                var grouped = target.GroupedThread() is not null;
                Require(target.IsOffered(), "Header ownership must be tested on the actual offered card.");
                (Button? Button, HistoryCardClickTracker.Region Region, bool LegacyExcluded) HitTarget(FrameworkElement element, double x)
                {
                    var point = element.TranslatePoint(new Point(x, element.ActualHeight / 2), bubble);
                    var source = bubble.InputHitTest(point);
                    var region = HistoryCardClickTracker.Classify(target, source, point);
                    var excluded = target.OrdinaryExcluded(source);
                    for (var hit = source as DependencyObject; hit is Visual; hit = VisualTreeHelper.GetParent(hit))
                        if (hit is Button button) return (button, region, excluded);
                    return (null, region, excluded);
                }
                var metadataRegion = grouped ? HistoryCardClickTracker.Region.BookmarkAndOrdinary :
                    HistoryCardClickTracker.Region.BookmarkOnly;
                var titleRegion = grouped ? HistoryCardClickTracker.Region.BookmarkAndOrdinary :
                    HistoryCardClickTracker.Region.Excluded;
                Require(HitTarget(metadata, metadata.ActualWidth * .2) == (null, metadataRegion, true) &&
                    HitTarget(metadata, metadata.ActualWidth * .8) == (null, metadataRegion, true),
                    "Speaker/time shares list navigation only in grouped scope; detail/chronology retain passive single click and independent marking.");
                Require(HitTarget(title, title.ActualWidth / 2) == (titleButton, titleRegion, true),
                    "The title's visual button must join the shared list pointer gesture only in grouped scope.");
                if (heading.ActualWidth - titleButton.TranslatePoint(new Point(titleButton.ActualWidth, 0), heading).X > 4)
                    Require(HitTarget(heading, heading.ActualWidth - 2) == (null, metadataRegion, true),
                        "Blank header is a grouped navigation surface and outside grouped scope has no single-click action.");
                return (metadata, titleButton);
            }
            var (_, activeHeader) = RequireHistoryHeaderTargets((DockPanel)ActiveContent().Content.Children[0],
                "話題A", HistoryButton("スレッド一覧に戻る"));
            Click(activeHeader);
            Layout("history title returns to the original list anchor");
            Require(Equals(anchor.GetValue(panels), "thread:" + topicA) && Destination().ThreadId == topicA &&
                editor.Text == "Aへの下書き", "Closing detail lost the original list position or draft.");
            OpenBySummary(topicB);
            Require(Destination().ThreadId == topicB && editor.Text.Length == 0,
                "A deliberate switch to B did not swap to B's draft.");
            editor.Text = "Bへの下書き";
            Click(leadingAction);
            Layout("return from B");
            OpenBySummary(topicA);
            Require(editor.Text == "Aへの下書き", "Returning to A did not restore its draft.");
            Click(leadingAction);
            Layout("return to thread list for movement");
            explicitlyRead.Clear();
            var moved = threadA with { Thread = new ThreadMembership(topicB, 3), ThreadTitle = "話題B",
                OriginalThread = new OriginalThreadMembership(threadA.Thread) };
            Invoke("UpdateHistory", new[] { moved, threadB, incoming }, new[] { incoming.Id });
            Layout("move existing A into B");
            Require(explicitlyRead.Count == 0 && editor.Text == "Aへの下書き",
                "Reprojecting a move marked a message read or lost the ongoing draft.");
            Invoke("RevealMessage", moved.Id);
            Layout("same identity after moving");
            Require(Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicB) &&
                Equals(anchor.GetValue(panels), moved.Id) && Active().Body.Text == moved.Text,
                "Movement did not preserve the original message's display identity.");
            Require(Equals(modeToggle.Content, "‹"), "The history navigation must offer a leftward return even without the composer.");
            Click(modeToggle);
            Layout("history navigation returns to the thread list");
            Require(Equals(modeToggle.Content, "▣") && type.GetField("_openedThread", Flags)!.GetValue(panels) is null,
                "The secondary back entry should return to the list without switching ordering.");
            Click(modeToggle);
            Layout("show chronological history");
            Require((string)modeToggle.Content == "☰", "The toggle did not show the current chronological view.");
            anchor.SetValue(panels, moved.Id);
            Invoke("Arrange");
            Layout("thread metadata in chronological history");
            var (chronologicalMetadata, _) = RequireHistoryHeaderTargets(
                (DockPanel)ActiveContent().Content.Children[0], "話題B", null);
            Require(chronologicalMetadata.Text.StartsWith("羽衣ちゃん　", StringComparison.Ordinal),
                "History metadata must put the speaker first, separately from the topic.");
            anchor.SetValue(panels, incoming.Id);
            Invoke("Arrange");
            Layout("same speaker for a linked reply");
            var (replyMetadata, _) = RequireHistoryHeaderTargets(
                (DockPanel)ActiveContent().Content.Children[0], "話題B", null);
            Require(replyMetadata.Text.StartsWith("羽衣ちゃん　", StringComparison.Ordinal),
                "An assistant reply must use the same speaker label as a standalone message.");
            Click(modeToggle);
            Layout("return to grouped history before clicking a preview");
            Invoke("CloseComposer");
            var laterUnread = new ChatMessage(103, "later-unread", "assistant", "Bの新着", null, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicB, 4), ThreadTitle = "話題B" };
            explicitlyRead.Clear();
            Invoke("UpdateHistory", new[] { moved, threadB, incoming, laterUnread }, new[] { laterUnread.Id });
            Invoke("OpenUnreadMessage", laterUnread.Id);
            Layout("locate unread without drilling in");
            Require(!explicitlyRead.Contains(laterUnread.Id), "The unread shortcut must not read a grouped preview before activation.");
            var unreadHeader = (DockPanel)ActiveContent().Content.Children[0];
            var (_, unreadTitle) = RequireHistoryHeaderTargets(unreadHeader, "話題B", null);
            var readOnlyButton = HistoryButton("この回答を既読にする");
            void RequireIndependentHitTarget(Button expected)
            {
                var point = expected.TranslatePoint(new Point(expected.ActualWidth / 2, expected.ActualHeight / 2), unreadHeader);
                for (var hit = unreadHeader.InputHitTest(point) as DependencyObject; hit is Visual; hit = VisualTreeHelper.GetParent(hit))
                    if (hit is Button button)
                    {
                        Require(ReferenceEquals(button, expected), "A history title or independent check resolved to the wrong visual control.");
                        return;
                    }
                Require(false, "A visible history title or check did not own its own hit area.");
            }
            RequireIndependentHitTarget(unreadTitle);
            RequireIndependentHitTarget(readOnlyButton);
            Click(readOnlyButton);
            Require(explicitlyRead.SetEquals([laterUnread.Id]) &&
                type.GetField("_openedThread", Flags)!.GetValue(panels) is null,
                "The check must only acknowledge the relevant preview, not navigate.");
            // This fixture records receipts without changing the source unread set.
            explicitlyRead.Clear();
            ClickListSurface(laterUnread.Id, topicB, title: true);
            Layout("activate the grouped unread preview by its title");
            string[] OfferedHistory() => ((List<string>)type.GetField("_renderedKeys", Flags)!.GetValue(panels)!)
                .Where(id => (bool)Invoke("IsOfferedHistoryRow", id)!).ToArray();
            var viaUnread = OfferedHistory();
            Require(Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicB) &&
                viaUnread.LastOrDefault() == laterUnread.Id && explicitlyRead.Contains(laterUnread.Id) &&
                Equals(type.GetField("_detailEndAnchor", Flags)!.GetValue(panels), laterUnread.Id) &&
                Destination().ThreadId == topicB,
                "The unread title must put its own message at the bottom and acknowledge only displayed unread messages.");
            Click(modeToggle);
            Layout("return to compare thread entry points");
            OpenBySummary(topicB);
            Require(type.GetField("_detailEndAnchor", Flags)!.GetValue(panels) is null &&
                OfferedHistory().LastOrDefault() == ((HistoryRow[])type.GetField("_history", Flags)!.GetValue(panels)!).Last().Id,
                "The summary retains the usual latest protected range, not an individual cursor.");
            Click(modeToggle);
            Layout("return before opening by clicking the unread body");
            Invoke("OpenUnreadMessage", laterUnread.Id);
            ClickListSurface(laterUnread.Id, topicB, title: false);
            Layout("open the same topic from its unread body");
            Require(OfferedHistory().SequenceEqual(viaUnread) &&
                Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicB) &&
                Equals(type.GetField("_detailEndAnchor", Flags)!.GetValue(panels), laterUnread.Id) &&
                Destination().ThreadId == topicB,
                "The unread body must use the same clicked-end range as its title.");
            Invoke("OpenBoth");
            Layout("reopen composer after comparing the entry points");
            var detailAnchor = anchor.GetValue(panels);
            var accepted = new ChatMessage(104, "local-send", "user", "Bへの返事", laterUnread.Id, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicB, 5), ThreadTitle = "話題B" };
            Invoke("UpdateHistory", new[] { moved, threadB, incoming, laterUnread, accepted }, Array.Empty<string>());
            Layout("passive history updates preserve the open thread reading position");
            Require(Equals(anchor.GetValue(panels), detailAnchor) &&
                Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicB),
                "A passive update hid the user's prior reading position.");
            Click(modeToggle);
            Layout("grouped view uses the same anchor behavior");
            anchor.SetValue(panels, "thread:" + topicB);
            Invoke("Arrange");
            Layout("show a grouped card before sending");
            var newTopic = new ChatMessage(105, "new-local-topic", "user", "別の話題", null, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicA, 1), ThreadTitle = "別の話題" };
            Invoke("UpdateHistory", new[] { moved, threadB, incoming, laterUnread, accepted, newTopic }, Array.Empty<string>());
            Layout("grouped passive update preserves reading position");
            Require(Equals(anchor.GetValue(panels), "thread:" + topicB) &&
                type.GetField("_openedThread", Flags)!.GetValue(panels) is null,
                "Grouped history must retain the viewing position on a passive update.");
            var localSendIntent = Invoke("CaptureSendPresentation");
            editor.IsReadOnly = true; // Acceptance can arrive before the send lock is released.
            try { Invoke("ShowAcceptedMessage", newTopic.Id, localSendIntent!); }
            finally { editor.IsReadOnly = false; }
            Layout("local acceptance opens the new topic and shows its user message");
            Require(Equals(type.GetField("_openedThread", Flags)!.GetValue(panels), topicA) &&
                Active().Body.Text == newTopic.Text && Destination() == new ThreadDestination(false, topicA) &&
                composerTitleText.Opacity == 1 && Equals(leadingAction.Content, "‹"),
                "Before any assistant reply, the visible thread, enabled title and next send must share the accepted thread.");
            var newTopicReply = new ChatMessage(106, "reply-new-local-topic", "assistant", "同じ話題への返信",
                newTopic.Id, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership(topicA, 2), ThreadTitle = "別の話題" };
            Invoke("UpdateHistory", new[] { moved, threadB, incoming, laterUnread, accepted, newTopic, newTopicReply },
                new[] { newTopicReply.Id });
            Invoke("CloseComposer");
            Invoke("FocusInput");
            Layout("opening the composer again after the assistant reply");
            Require(Destination() == new ThreadDestination(false, topicA) && composerTitleText.Opacity == 1,
                "Passive receipt and reopening the composer must not release the detailed thread destination.");
            Invoke("SetDraftText", "");
            Invoke("SetDraftAttachmentNames", new[] { "attachment-only.txt" }, true);
            Click(modeToggle);
            Layout("return to the list after local acceptance");
            Require(Destination() == new ThreadDestination(false, topicA),
                "Returning to the list must retain the destination of an attachment-only draft.");
            Invoke("SetDraftAttachmentNames", Array.Empty<string>(), true);
            if (!Destination().StartNew) Click(leadingAction);
            var stalePresentation = Invoke("CaptureSendPresentation");
            Invoke("SetDraftText", "新しい下書き");
            Invoke("RecordConversationInput", false);
            var delayed = new ChatMessage(107, "delayed-topic", "user", "遅れた受付", null, DateTimeOffset.UnixEpoch)
                { Thread = new ThreadMembership("later-topic", 1), ThreadTitle = "遅れた話題" };
            Invoke("UpdateHistory", new[] { newTopic, newTopicReply, delayed }, Array.Empty<string>());
            var anchorBeforeDelayed = anchor.GetValue(panels);
            Invoke("ShowAcceptedMessage", delayed.Id, stalePresentation!);
            Invoke("ShowAcceptedMessage", delayed.Id, Invoke("CaptureSendPresentation")!);
            Layout("late and duplicate acceptance preserve the newer draft");
            Require(Equals(anchorBeforeDelayed, anchor.GetValue(panels)) &&
                type.GetField("_openedThread", Flags)!.GetValue(panels) is null &&
                Destination().StartNew && editor.Text == "新しい下書き",
                "A late or duplicate receipt must not take over the view or draft.");
            Invoke("SetDraftText", "");
            var summaryMessages = Enumerable.Range(1, 20).SelectMany(i => new[] { 1, 2 }.Select(position =>
                new ChatMessage(200 + i * 2 + position, $"summary-{i}-{position}", "user",
                    $"本文{i}", null, DateTimeOffset.UnixEpoch.AddSeconds(i))
                { Thread = new ThreadMembership($"topic-{i}", position), ThreadTitle = $"話題{i}" })).ToArray();
            Invoke("UpdateHistory", summaryMessages, Array.Empty<string>());
            Invoke("SelectLatest");
            LayoutReplyCandidate("newest read summary is the suggested target");
            Require(composerTitleText.Text == "話題20" && composerTitleText.Opacity < 1 && Destination().StartNew,
                "Unfixed reply must reflect the newest visible read summary. " + ReplyCandidateDetails());
            Require(Equals(Invoke("ComposerShortcutThread"), "topic-20"),
                "The composer shortcut must use the visible dimmed thread title.");
            for (var i = 0; i < 19 && composerTitleText.Text == "話題20"; i++)
            {
                Invoke("MoveHistory", -1);
                LayoutReplyCandidate("scroll back to another visible read summary");
            }
            var scrolledTitle = composerTitleText.Text;
            Require(scrolledTitle.Length != 0 && scrolledTitle != "話題20",
                "The unfixed title must follow list scrolling. " + ReplyCandidateDetails());
            Require(Equals(Invoke("ComposerShortcutThread"), "topic-" + scrolledTitle["話題".Length..]),
                "Scrolling to a different dimmed title must change the shortcut, regardless of the last-opened thread.");
            Click(leadingAction);
            Require(Destination().ThreadId == "topic-" + scrolledTitle["話題".Length..] && composerTitleText.Opacity == 1,
                "Re-fixing must select the summary currently shown, not the old fixed topic. " + ReplyCandidateDetails());
            Require(Equals(Invoke("ComposerShortcutThread"), Destination().ThreadId),
                "Fixing the displayed title must not switch the shortcut to another target.");
            Invoke("CloseComposer");
            var old = threadB with { Text = longText };
            var recentA = laterUnread with { Thread = new ThreadMembership(topicB, 2) };
            var recentB = accepted with { Thread = new ThreadMembership(topicB, 3) };
            Invoke("UpdateHistory", new[] { old, recentA, recentB }, Array.Empty<string>());
            OpenBySummary(topicB);
            Require(Equals(anchor.GetValue(panels), recentA.Id) && Active().Body.Text == recentA.Text &&
                stack.Children.Cast<UIElement>().Count(card => (bool)offered.Invoke(stack, [card])!) == 2,
                "Opening a summary must skip older auto-collapse candidates and show both fitting recent cards.");
            var recentSend = accepted with { Id = "recent-send", Sequence = 106, Thread = new ThreadMembership(topicB, 4) };
            Invoke("UpdateHistory", new[] { old, recentA, recentB, recentSend }, Array.Empty<string>());
            var lastInput = type.GetField("_historyIdleSince", Flags)!;
            var beforeAccepted = lastInput.GetValue(panels);
            Invoke("ShowAcceptedMessage", recentSend.Id, Invoke("CaptureSendPresentation")!);
            Layout("local acceptance shows the recent range within the current thread");
            Require(Equals(beforeAccepted, lastInput.GetValue(panels)),
                "Relay acceptance must not count the send gesture a second time.");
            var live = (System.Collections.IDictionary)type.GetField("_liveHistory", Flags)!.GetValue(panels)!;
            var newest = live[recentSend.Id];
            Require(newest is not null && (bool)offered.Invoke(stack, [newest.GetType().GetProperty("Card")!.GetValue(newest)])! &&
                Equals(anchor.GetValue(panels), recentA.Id),
                "Local acceptance must show the newest sent message together with the other protected messages.");
            explicitlyRead.Clear();
            var renderedBeforeIdle = OfferedHistory();
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(2));
            Layout("idle fades but does not change the rendered slice");
            Require(OfferedHistory().SequenceEqual(renderedBeforeIdle) && ActiveContent().Card.Opacity < 1,
                "The warning must dim without removing or moving the displayed history.");
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("idle hides history without hiding the upper navigation");
            Require(OfferedHistory().Length == 0 && explicitlyRead.Count == 0 &&
                ((ButtonBase)type.GetField("_older", Flags)!.GetValue(panels)!).IsEnabled,
                "An unread-free view must be recoverable through the normal navigation after timing out.");
            Invoke("ScrollHistoryWheel", 120);
            Layout("ordinary wheel-up reveals the newest hidden card");
            Require(OfferedHistory().Contains(recentSend.Id) && ActiveContent().Card.Opacity == 1,
                "Standard history scrolling must recover the hidden card at normal opacity.");
            Invoke("FocusInput");
            editor.Text = "";
            Layout("composer open before auto-hide");
            Invoke("HoldComposerIdle", true);
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("history hidden while the composer is available");
            Require(OfferedHistory().Length == 0, "The composer wheel fixture must begin with hidden history.");
            var composerWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            editor.RaiseEvent(composerWheel);
            Layout("wheel-up in the composer directly reveals the newest hidden card");
            Require(composerWheel.Handled && OfferedHistory().Contains(recentSend.Id) &&
                ActiveContent().Card.Opacity == 1,
                "A non-scrolling composer must forward the first wheel-up to history.");
            Invoke("HoldComposerIdle", false);
            editor.Text = longText;
            editor.ScrollToHome();
            Layout("long draft can scroll down");
            var anchorBeforeDraftWheel = anchor.GetValue(panels);
            var draftWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            var beforeDraftWheel = lastInput.GetValue(panels);
            editor.RaiseEvent(draftWheel);
            Require(!Equals(beforeDraftWheel, lastInput.GetValue(panels)),
                "A wheel consumed by the draft must still rearm the shared clock.");
            Layout("wheel down scrolls draft before history");
            Require(draftWheel.Handled && editor.VerticalOffset > 0 &&
                Equals(anchorBeforeDraftWheel, anchor.GetValue(panels)),
                "A scrollable draft must take precedence without moving history.");
            Invoke("CloseComposer");
            Layout("restore the history-only verification layout");
            Invoke("SetHistoryAutoHideMinutes", 0);
            Invoke("AdvanceHistoryIdle", TimeSpan.FromHours(1));
            Layout("idle timer off");
            Require(OfferedHistory().Contains(recentSend.Id) && ActiveContent().Card.Opacity == 1,
                "Off must not fade or hide the displayed history.");
            var unreadShortcut = (Button)type.GetProperty("UnreadButton")!.GetValue(panels)!;
            var openedThread = type.GetField("_openedThread", Flags)!;
            var shortcutMessages = new[] { threadA, old, recentA, recentB, recentSend };
            Invoke("UpdateHistory", shortcutMessages, new[] { threadA.Id, recentA.Id });
            Layout("new arrivals in the open thread and another topic");
            explicitlyRead.Clear();
            Click(unreadShortcut);
            Layout("unread shortcut stays in the open thread when possible");
            Require(Equals(openedThread.GetValue(panels), topicB) &&
                OfferedHistory().Contains(recentA.Id) && !explicitlyRead.Contains(recentA.Id),
                "Unread in the current thread must be located without switching topics or acknowledging it.");

            Invoke("UpdateHistory", shortcutMessages, new[] { threadA.Id });
            Invoke("SetHistoryAutoHideMinutes", 3);
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("open thread hides all its read history");
            Require(Equals(openedThread.GetValue(panels), topicB) && OfferedHistory().Length == 0,
                "The fallback fixture must have a thread still open but no visible cards.");
            explicitlyRead.Clear();
            Click(unreadShortcut);
            Layout("unread shortcut returns to the grouped list and shows the unread preview");
            Require(openedThread.GetValue(panels) is null && Equals(modeToggle.Content, "▣") &&
                OfferedHistory().Contains(threadA.Id) && explicitlyRead.Count == 0,
                "Unread in another thread must be located in the grouped list without acknowledging it.");
            Phase("Composer follows the visible history and uses the ordinary closed state");
            bool ComposerIsOpen() => (bool)type.GetProperty("ComposerOpen")!.GetValue(panels)!;
            FrameworkElement ComposerSurface() => (FrameworkElement)type.GetField("_composerBubble", Flags)!.GetValue(panels)!;
            void MoveFocusAway()
            {
                owner.Activate();
                Layout("move focus away from editor");
            }

            Invoke("UpdateHistory", new[] { recentSend }, new[] { recentSend.Id });
            Invoke("ShowMessage", recentSend.Id);
            Invoke("FocusInput");
            editor.Text = "";
            MoveFocusAway();
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("one offered unread row keeps an empty composer opaque");
            Require(ComposerIsOpen() && ComposerSurface().Opacity == 1 && OfferedHistory().Contains(recentSend.Id),
                "Protected unread history must keep the open composer at full opacity.");

            editor.Text = "保存する下書き";
            MoveFocusAway();
            Invoke("UpdateHistory", new[] { recentSend }, Array.Empty<string>());
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("a draft independently keeps the composer visible");
            Require(ComposerIsOpen() && ComposerSurface().Opacity == 1 && editor.Text == "保存する下書き",
                "A draft must stay visible and unchanged without unread history.");

            Invoke("ToggleHistory");
            Invoke("SetDraftAttachmentNames", new[] { "draft.txt" }, true);
            editor.Text = "";
            MoveFocusAway();
            Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
            Layout("attachment alone keeps the composer visible");
            Require(ComposerIsOpen() && ComposerSurface().Opacity == 1,
                "A draft consisting only of attachments must keep the composer visible.");
            Invoke("SetDraftAttachmentNames", Array.Empty<string>(), true);
            Invoke("SetHistoryAutoHideMinutes", 5);
            Invoke("SetHistoryAutoHideMinutes", 3);
            // This checks injected idle durations, not the dispatcher clock.
            // Keep external pointer/focus activity out of this one fixture.
            var idleTimer = (DispatcherTimer)type.GetField("_historyIdleTimer", Flags)!.GetValue(panels)!;
            var protectedInteraction = type.GetProperty("ComposerInteractionActive", Flags)!;
            var idleState = type.GetField("_historyIdle", Flags)!.GetValue(panels)!;
            var idleStage = idleState.GetType().GetProperty("Stage", Flags)!;
            var oldHitTest = root.IsHitTestVisible;
            bool InteractionActive() => (bool)protectedInteraction.GetValue(panels)!;
            void LogIdle(string stage)
            {
                var surface = ComposerSurface();
                var history = type.GetProperty("HistoryOpen", Flags)!.GetValue(panels);
                var attachments = (string[])type.GetField("_draftAttachmentNames", Flags)!.GetValue(panels)!;
                Console.WriteLine(FormattableString.Invariant(
                    $"INFORMATION composer idle {stage}: stage={idleStage.GetValue(idleState)}, history={history}, open={ComposerIsOpen()}, opacity={surface.Opacity:F2}, protected={InteractionActive()}, activeWindow={window.IsActive}, focused={editor.IsKeyboardFocusWithin}, hover={surface.IsMouseOver}, capture={surface.IsMouseCaptureWithin}, draftUnits={editor.Text.Length}, attachments={attachments.Length}"));
            }
            try
            {
                idleTimer.Stop();
                var beforePassive = lastInput.GetValue(panels);
                foreach (var surface in new UIElement[] { stack, ComposerSurface(),
                    (UIElement)type.GetField("_navFrame", Flags)!.GetValue(panels)! })
                {
                    surface.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                        { RoutedEvent = Mouse.MouseEnterEvent });
                    surface.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                        { RoutedEvent = Mouse.MouseLeaveEvent });
                }
                root.IsHitTestVisible = false;
                Keyboard.ClearFocus();
                MoveFocusAway();
                Require(Equals(beforePassive, lastInput.GetValue(panels)),
                    "Hover and passively losing focus must leave the idle clock unchanged.");
                if (InteractionActive()) LogIdle("unexpected protection before advance");
                Require(!InteractionActive(), "The empty-composer fixture still has an active interaction.");
                Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(2));
                Layout("empty composer alone dims without moving its state");
                if (!ComposerIsOpen() || ComposerSurface().Opacity >= 1) LogIdle("after two minutes");
                Require(ComposerIsOpen() && ComposerSurface().Opacity < 1, "An unprotected composer must dim before expiry.");
                Invoke("AdvanceHistoryIdle", TimeSpan.FromMinutes(3));
                Layout("empty composer alone closes as if closed manually");
                if (ComposerIsOpen() || window.IsVisible) LogIdle("after three minutes");
                Require(!ComposerIsOpen() && !window.IsVisible,
                    "Auto-hide must enter the ordinary closed state rather than retain a hidden open composer.");
            }
            finally
            {
                root.IsHitTestVisible = oldHitTest;
                Invoke("UpdateHistoryIdleTimer");
            }
            var beforeReceive = lastInput.GetValue(panels);
            Invoke("UpdateHistory", new[] { recentSend }, new[] { recentSend.Id });
            Invoke("ShowMessage", recentSend.Id);
            Layout("new history does not reopen the closed composer");
            Require(!ComposerIsOpen() && OfferedHistory().Contains(recentSend.Id) &&
                Equals(beforeReceive, lastInput.GetValue(panels)),
                "Receiving must keep the new unread row visible without reopening input or rearming the clock.");
            Phase("Attachment previews follow history disclosure");
            Invoke("SetHistoryAutoHideMinutes", 0);
            var imageFile = new MessageAttachment(Guid.NewGuid(), "preview.png", 400, new string('0', 64));
            var imageCard = new ChatMessage(400, "attachment-image", "assistant", "一行だけの本文", null, DateTimeOffset.UnixEpoch)
                { Attachments = [imageFile] };
            var loads = new List<string>();
            var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
            Func<string, MessageAttachment, Action, Task<BitmapSource?>> fakeLoad = (id, attachment, _) =>
            {
                Require(attachment.Id == imageFile.Id, "Wrong attachment selected for preview.");
                loads.Add(id);
                return Task.FromResult<BitmapSource?>(bitmap);
            };
            var loadEvent = type.GetEvent("LoadAttachmentPreviewRequested", Flags)!;
            loadEvent.GetAddMethod(true)!.Invoke(panels, [fakeLoad]);
            Invoke("UpdateHistory", new[] { imageCard }, Array.Empty<string>());
            Invoke("SelectLatest");
            Layout("auto preview in an expanded short card");
            Layout("allow the visible preview worker to settle");
            var imageEntry = live[imageCard.Id]!;
            var strip = (UniformGrid)imageEntry.GetType().GetProperty("AttachmentStrip")!.GetValue(imageEntry)!;
            var disclosure = (Button)imageEntry.GetType().GetProperty("Disclosure")!.GetValue(imageEntry)!;
            var previewImage = (Image)((Grid)strip.Children[0]).Children[0];
            Require(disclosure.IsVisible && strip.IsVisible && strip.ActualHeight > 0 &&
                ReferenceEquals(previewImage.Source, bitmap) && loads.SequenceEqual(new[] { imageCard.Id }),
                "An expanded short card must load its preview by default and remain collapsible.");
            var attachmentPanel = (StackPanel)strip.Parent;
            var attachmentRow = (DockPanel)attachmentPanel.Children[0];
            Require(attachmentRow.Children.OfType<Button>().Count() == 1 &&
                Equals(attachmentRow.Children.OfType<Button>().Single().Content, "\uE896"),
                "Attachment rows must offer download only; opening images is a card action.");
            RequireDisclosure(disclosure, true, "本文と画像を折りたたむ");
            CheckHistoryHeader(["画像だけ閉じる", "本文と画像を折りたたむ", "ブックマークに追加", "この発言の全文をコピー"]);
            var openHeight = ActiveContent().Card.ActualHeight;
            Click(disclosure);
            Layout("collapsed card hides its preview");
            RequireDisclosure(disclosure, false, "本文と画像を表示");
            Require(!strip.IsVisible && ActiveContent().Card.ActualHeight < openHeight,
                "Collapsed cards must stop reserving the preview's vertical space.");
            var onlyImages = (Button)imageEntry.GetType().GetProperty("AttachmentDisclosure")!.GetValue(imageEntry)!;
            var collapsedHeight = ActiveContent().Card.ActualHeight;
            Require(onlyImages.IsVisible && Equals(onlyImages.ToolTip, "画像だけ展開する"),
                "A collapsed image card offers its own image-only action.");
            CheckHistoryHeader(["画像だけ展開する", "本文と画像を表示", "ブックマークに追加", "この発言の全文をコピー"]);
            Click(onlyImages);
            Layout("open only the image strip without expanding the body");
            RequireDisclosure(disclosure, false, "本文と画像を表示");
            Require(strip.IsVisible && Equals(onlyImages.ToolTip, "画像だけ閉じる") &&
                ActiveContent().Card.ActualHeight > collapsedHeight && loads.Count == 1,
                "Image-only opening changes only the strip and reuses the same thumbnail.");
            Click(onlyImages);
            Layout("close only the image strip");
            Require(!strip.IsVisible && ActiveContent().Card.ActualHeight == collapsedHeight,
                "Independent close restores the collapsed height.");
            Click(onlyImages);
            Layout("reopen only the images");
            Click(disclosure);
            Layout("reopening the card restores the retained image");
            Require(strip.IsVisible && ReferenceEquals(previewImage.Source, bitmap) && loads.Count == 1,
                "Reopening a retained card must show the existing thumbnail without decoding again.");
            Click(onlyImages);
            Layout("an open card can hide only the strip");
            RequireDisclosure(disclosure, true, "本文と画像を折りたたむ");
            Require(!strip.IsVisible, "One can hide images while the body stays open.");
            Click(disclosure);
            Layout("the combined control resets the image-only override");
            Click(disclosure);
            Layout("the combined control restores the default expanded preview");
            Require(strip.IsVisible && loads.Count == 1, "Combined opening restores all images.");
            var longImageCard = imageCard with { Id = "attachment-long-body", Text = longText };
            Invoke("UpdateHistory", new[] { longImageCard }, Array.Empty<string>());
            Invoke("SelectLatest");
            Layout("image-only action with a body that has a real excerpt");
            var longEntry = live[longImageCard.Id]!;
            var longDisclosure = (Button)longEntry.GetType().GetProperty("Disclosure")!.GetValue(longEntry)!;
            var longImageButton = (Button)longEntry.GetType().GetProperty("AttachmentDisclosure")!.GetValue(longEntry)!;
            Click(longDisclosure);
            Layout("collapse the long body");
            var excerpt = ((TextBox)longEntry.GetType().GetProperty("Plain")!.GetValue(longEntry)!).Text;
            Require(excerpt.Length < longText.Length && longImageButton.IsVisible, "The long body starts truncated.");
            Click(longImageButton);
            Layout("show images alongside the unchanged excerpt");
            RequireDisclosure(longDisclosure, false, "本文と画像を表示");
            Require(((TextBox)longEntry.GetType().GetProperty("Plain")!.GetValue(longEntry)!).Text == excerpt &&
                Equals(longImageButton.ToolTip, "画像だけ閉じる"),
                "Opening images must not change the visible excerpt or expand the body.");
            loadEvent.GetRemoveMethod(true)!.Invoke(panels, [fakeLoad]);
            Console.WriteLine("PASS history rendering and navigation before extended-draft stress");

            // This fixture edits the WPF TextBox programmatically, not via a
            // keyboard or IME. Keeping it unfocused prevents an OS text-service
            // callback from querying a stale caret line across the bulk edit,
            // undo and close. The live editor and earlier focus checks are unchanged.
            var wasFocusable = editor.Focusable;
            var wasInputMethodEnabled = InputMethod.GetIsInputMethodEnabled(editor);
            editor.Focusable = false;
            InputMethod.SetIsInputMethodEnabled(editor, false);
            try
            {
                ShowFixture("attachment-long-body");
                Invoke("SetDraftText", longText);
                Invoke("OpenBoth");
                Layout("extended draft setup");
                Require(editor.IsVisible && editor.Text == longText,
                    "The extended-draft stress check did not open the baseline editor.");
                editor.CaretIndex = editor.Text.Length;
                editor.ScrollToEnd();
                Layout("extended draft baseline caret");
                Phase("Draft: retain text beyond the legacy send limit");
                var extended = string.Concat(Enumerable.Repeat("日本語😀\r\n", 5000)) + "末尾";
                Require(editor.MaxLength == 0 && extended.Length > ConversationTextLimits.LegacyCodeUnitLimit,
                    "The draft editor must not impose the legacy transport limit.");
                Require(!editor.IsKeyboardFocusWithin, "The programmatic draft fixture must not attach the system IME.");
                editor.SelectAll();
                editor.SelectedText = extended;
                Require(editor.Text == extended && Equals(type.GetProperty("DraftText")!.GetValue(panels), extended),
                    "An over-limit native edit must retain the whole draft, including the last line.");
                editor.Undo();
                Require(editor.Text == longText && Equals(type.GetProperty("DraftText")!.GetValue(panels), longText),
                    "Undo must restore the previous draft without data loss.");
                Invoke("CloseComposer");
                Invoke("UpdateHistory", new[]
                {
                    new ChatMessage(4, "rich", "assistant", markdown, null, DateTimeOffset.UnixEpoch),
                    new ChatMessage(5, "after-rich", "assistant", "次の発言", null, DateTimeOffset.UnixEpoch)
                }, new[] { "rich" });
                ShowFixture("rich");
                Layout("Markdown history immediately after closing the extended draft");
            }
            finally
            {
                InputMethod.SetIsInputMethodEnabled(editor, wasInputMethodEnabled);
                editor.Focusable = wasFocusable;
            }
            Console.WriteLine("PASS extended draft: native edit, undo and close");
            Phase("Visible history and composer navigation sequence");
            bool HistoryIsOpen() => (bool)type.GetProperty("HistoryOpen")!.GetValue(panels)!;
            var tail = new ChatMessage(701, "shortcut-tail", "assistant", "末尾", null, DateTimeOffset.UnixEpoch);
            Invoke("UpdateHistory", new[] { tail }, Array.Empty<string>());
            Invoke("SetDraftText", "維持するショートカット用下書き");
            Invoke("OpenBoth");
            Layout("shortcut latest");
            var bottomArrow = (RepeatButton)type.GetField("_newer", Flags)!.GetValue(panels)!;
            var topArrow = (RepeatButton)type.GetField("_older", Flags)!.GetValue(panels)!;
            var stableDestination = Destination();
            ClickArrow(bottomArrow);
            Require(!HistoryIsOpen() && ComposerIsOpen() && editor.Text == "維持するショートカット用下書き",
                "At the actual latest tail, Down must leave the composer open.");
            // A reversal is an independent operation; this also exercises a
            // navigation control when only the composer is visible.
            ClickArrow(topArrow);
            Require(HistoryIsOpen() && ComposerIsOpen() && OfferedHistory().Contains(tail.Id),
                "Up from the composer must restore latest history with the composer still visible.");
            var nav = (UIElement)type.GetField("_navFrame", Flags)!.GetValue(panels)!;
            Invoke("ResetWheelJourney");
            void WheelOnNavigation(int delta)
            {
                nav.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                    { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                Layout("History and composer wheel continuation");
            }
            WheelOnNavigation(-360);
            Require(!HistoryIsOpen() && ComposerIsOpen(),
                "A single multi-notch wheel message must not skip the composer stage.");
            WheelOnNavigation(120);
            Require(HistoryIsOpen() && ComposerIsOpen() && Destination() == stableDestination &&
                editor.Text == "維持するショートカット用下書き",
                "Reversing the wheel must restore the latest view and preserve the draft/destination.");
            // The retained logical route is invoked without a current WPF
            // hit target. The native hook itself requires the separate
            // cross-process Windows acceptance check.
            var gestureTarget = type.Assembly.GetType("HagoromoChan.Desktop.ScrollGestureTarget")!;
            var navigationTarget = Enum.Parse(gestureTarget, "Navigation");
            Invoke("ResetWheelJourney");
            Invoke("ContinueOwnedWheel", navigationTarget, -360);
            Layout("retained route after the pointer left the shrinking history surface");
            Require(!HistoryIsOpen() && ComposerIsOpen() && Destination() == stableDestination &&
                editor.Text == "維持するショートカット用下書き",
                "Routed continuation must preserve the existing one-stage transition, destination and draft.");
            Invoke("ContinueOwnedWheel", navigationTarget, 120);
            Layout("retained route reverses without a current hover target");
            Require(HistoryIsOpen() && ComposerIsOpen() && Destination() == stableDestination &&
                editor.Text == "維持するショートカット用下書き",
                "Routed reversal restores the same history and keeps the unchanged draft.");
            Invoke("SetDraftText", "");
            Invoke("ResetEmptyReplyOnThreadList");
            var olderThread = tail with { Sequence = 700, Id = "shortcut-older-thread",
                Thread = new ThreadMembership("shortcut-topic", 1), ThreadTitle = "一つ上の話題" };
            Invoke("UpdateHistory", new[] { olderThread, tail }, Array.Empty<string>());
            Invoke("SelectLatest");
            Layout("blank composer title at the latest-only anchor");
            // SelectLatest intentionally anchors the final row. It is not
            // a request to reveal the preceding thread as well. Prove the old
            // test setup has no visible thread before testing the fallback.
            HistoryRow[] ShortcutRows(string field) => (HistoryRow[])type.GetField(field, Flags)!.GetValue(panels)!;
            string[] LaidOutShortcutRows() => ShortcutRows("_renderedRows")
                .Where(row => Invoke("IsLaidOutHistoryRow", row) is true).Select(row => row.Id).ToArray();
            string ShortcutDetails() => $"anchor={anchor.GetValue(panels)}, pin={type.GetField("_pinnedHistoryAnchor", Flags)!.GetValue(panels)}, " +
                $"projected={string.Join(",", ShortcutRows("_history").Select(row => row.Id))}, " +
                $"candidates={string.Join(",", ShortcutRows("_renderedRows").Select(row => row.Id))}, " +
                $"offered={string.Join(",", OfferedHistory())}, actual={string.Join(",", LaidOutShortcutRows())}, " +
                $"title=[{composerTitleText.Text}], shortcut={Invoke("ComposerShortcutThread") ?? "<none>"}, " +
                $"composerOpen={ComposerIsOpen()}, historyOpen={HistoryIsOpen()}";
            Console.WriteLine("INFORMATION blank title latest-only: " + ShortcutDetails());
            Require(ComposerIsOpen() && HistoryIsOpen() && Equals(anchor.GetValue(panels), tail.Id) &&
                ShortcutRows("_history").Select(row => row.Id).SequenceEqual([olderThread.Id, tail.Id]) &&
                ShortcutRows("_renderedRows").Select(row => row.Id).SequenceEqual([tail.Id]) &&
                OfferedHistory().SequenceEqual([tail.Id]) && LaidOutShortcutRows().SequenceEqual([tail.Id]),
                "The latest-only fixture must exclude its preceding thread from the actual visible range. " + ShortcutDetails());
            Require(composerTitleText.Text.Length == 0 && Invoke("ComposerShortcutThread") is null,
                "A blank title must not use a thread merely present in the history projection. " + ShortcutDetails());

            // With both surfaces open, a fresh Up is genuine history
            // navigation. Unlike mutating the private anchor or forcing a
            // fake visible card, this exercises the actual button route.
            ClickArrow(topArrow);
            Layout("blank composer title falls back to a visible thread above an unthreaded row");
            Console.WriteLine("INFORMATION blank title both rows: " + ShortcutDetails());
            Require(ComposerIsOpen() && HistoryIsOpen() && Equals(anchor.GetValue(panels), olderThread.Id) &&
                Equals(type.GetField("_pinnedHistoryAnchor", Flags)!.GetValue(panels), olderThread.Id) &&
                ShortcutRows("_renderedRows").Select(row => row.Id).SequenceEqual([olderThread.Id, tail.Id]) &&
                OfferedHistory().SequenceEqual([olderThread.Id, tail.Id]) &&
                LaidOutShortcutRows().SequenceEqual([olderThread.Id, tail.Id]),
                "Fallback requires both cards actually displayed in the expected order after Up. " + ShortcutDetails());
            Require(composerTitleText.Text.Length == 0 && Equals(Invoke("ComposerShortcutThread"), "shortcut-topic"),
                "A blank title must skip the visible unthreaded last row and use the lowest visible thread. " + ShortcutDetails());

            Invoke("UpdateHistory", new[] { tail }, Array.Empty<string>());
            Layout("blank composer title without a visible thread");
            Console.WriteLine("INFORMATION blank title after thread removal: " + ShortcutDetails());
            Require(OfferedHistory().SequenceEqual([tail.Id]) && LaidOutShortcutRows().SequenceEqual([tail.Id]) &&
                composerTitleText.Text.Length == 0 && Invoke("ComposerShortcutThread") is null,
                "A blank title with only unthreaded rows must not open a thread. " + ShortcutDetails());
            Console.WriteLine("PASS blank composer title: latest-only, visible predecessor and removal");

            Phase("Cloud metadata-only thread, read-only destination and paged history");
            var cloudId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
            var cloudIdentity = new CloudConversationIdentity("chatgpt", "owner-fixture", "opaque-fixture");
            var cloudMetadata = new CloudConversationMetadata(cloudIdentity, "work", "クラウド会話",
                true, "project-fixture", "試験プロジェクト", DateTimeOffset.UnixEpoch.AddMinutes(4),
                DateTimeOffset.UnixEpoch.AddMinutes(3), "最新の抜粋");
            var external = new CloudConversationThread(cloudId, cloudMetadata);
            var requests = new List<(string ThreadId, string? Before)>();
            Action<string, string?, bool> requestObserver = (threadId, before, _) => requests.Add((threadId, before));
            type.GetEvent("CloudHistoryRequested", Flags)!.GetAddMethod(true)!.Invoke(panels, [requestObserver]);
            var provisionalExternal = external with { Metadata = cloudMetadata with { LatestExcerpt = null } };
            Invoke("UpdateCloudHistory", 1L, "chatgpt", "owner-fixture", new[] { provisionalExternal },
                Array.Empty<CloudCachedMessage>(), new[] { new CloudThreadHistoryState(cloudId, false, false,
                    "一覧の再確認待ち", false, false, true) }, Array.Empty<string>());
            Invoke("SelectLatest");
            Layout("restored catalog metadata appears in the existing list");
            Require(Invoke("IsOfferedHistoryRow", "thread:" + cloudId) is true,
                "The metadata-only conversation must have a real summary card.");
            Invoke("NavigateThreadTitle", cloudId, true);
            Layout("metadata-only cloud thread opens in the existing detail");
            Require(Destination().ThreadId == cloudId &&
                (bool)type.GetProperty("DraftTargetsCloud", Flags)!.GetValue(panels)! &&
                composerTitleText.Text == "クラウド会話" &&
                ((TextBlock)type.GetField("_composerCloudMetadata", Flags)!.GetValue(panels)!).Text.Contains("試験プロジェクト") &&
                requests.Count == 0,
                "Opening a provisional cached summary preserves the destination but does not request history before confirmation.");
            Invoke("UpdateCloudHistory", 1L, "chatgpt", "owner-fixture", new[] { external },
                Array.Empty<CloudCachedMessage>(), Array.Empty<CloudThreadHistoryState>(), Array.Empty<string>());
            Require(requests.SequenceEqual(new[] { (cloudId, (string?)null) }) && Destination().ThreadId == cloudId,
                "Current catalog confirmation automatically requests the opened thread once without user reopening it.");
            Invoke("SetDraftText", "クラウド下書き");
            var latestCloud = new CloudCachedMessage("cloud-fixture-latest", cloudId,
                new("remote-latest", "assistant", "クラウド履歴", DateTimeOffset.UnixEpoch.AddMinutes(3),
                    DateTimeOffset.UnixEpoch.AddMinutes(3), 2, true, true));
            Invoke("UpdateCloudHistory", 1L, "chatgpt", "owner-fixture", new[] { external },
                new[] { latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, true, null) },
                new[] { latestCloud.MessageId });
            Layout("cloud history returned from the simulated reader");
            Require((int)type.GetProperty("CombinedUnreadCount", Flags)!.GetValue(panels)! == 1,
                "Verified external answer contributes to the same unread count.");
            Require(OfferedHistory().Contains(latestCloud.MessageId) && Destination().ThreadId == cloudId &&
                editor.Text == "クラウド下書き", "History arrival must not redirect or overwrite the cloud draft.");
            var externalCard = live[latestCloud.MessageId]!;
            var externalCardType = externalCard.GetType();
            var externalTitle = (TextBlock)externalCardType.GetProperty("Header")!.GetValue(externalCard)!;
            var externalProject = (TextBlock)externalCardType.GetProperty("CloudSubtitle")!.GetValue(externalCard)!;
            var externalRole = (TextBlock)externalCardType.GetProperty("Metadata")!.GetValue(externalCard)!;
            var composerProject = (TextBlock)type.GetField("_composerCloudMetadata", Flags)!.GetValue(panels)!;
            Require(externalTitle.Text == "クラウド会話" && externalRole.Text.StartsWith("Work回答") &&
                externalProject.Text == "Work　プロジェクト：試験プロジェクト" &&
                !externalRole.Text.Contains("プロジェクト") &&
                composerProject.Text == externalProject.Text &&
                !ReferenceEquals(VisualTreeHelper.GetParent(composerProject), VisualTreeHelper.GetParent(composerTitleText)),
                "External message, title, and project must use separate labels, including the composer subtitle.");
            var externalFrame = (FrameworkElement)externalCardType.GetProperty("Card")!.GetValue(externalCard)!;
            var roleY = externalRole.TranslatePoint(new Point(), externalFrame).Y;
            var titleY = externalTitle.TranslatePoint(new Point(), externalFrame).Y;
            var projectY = externalProject.TranslatePoint(new Point(), externalFrame).Y;
            var titleButton = (Button)externalCardType.GetProperty("HeaderAction")!.GetValue(externalCard)!;
            Require(projectY < titleY && Math.Abs(titleY - roleY) < 3 && externalProject.ActualHeight > 0 &&
                ReferenceEquals(VisualTreeHelper.GetParent(titleButton), VisualTreeHelper.GetParent(externalRole)) &&
                externalTitle.FontSize == externalRole.FontSize,
                "A separate small project line sits above the existing same-row title and role style, not a separate large title.");
            Require(composerProject.TranslatePoint(new Point(), window).Y <
                composerTitleText.TranslatePoint(new Point(), window).Y,
                "The small composer metadata line must also appear above its standard title.");

            // Real one-record partial history: the empty-history hint used to
            // be hidden whenever the single card fitted, and with the composer
            // closed the wheel was diverted to opening the input surface.
            Invoke("UpdateCloudHistory", 1L, "chatgpt", "owner-fixture", new[] { external },
                new[] { latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, true,
                    "履歴欠損の可能性あり（取得済み発言を表示）", false, false, false, true) },
                new[] { latestCloud.MessageId });
            Invoke("CloseComposer");
            Layout("partial cloud history and notice without the composer");
            var gapHint = (TextBlock)type.GetField("_historyUnavailable", Flags)!.GetValue(panels)!;
            RequirePaperBrush(gapHint.Background, 0xFFF7E5, "Persistent history hint");
            Require(OpaqueInk(gapHint.Foreground), "Persistent hint text must not fade with its background.");
            var hintPaint = gapHint.Background;
            panels.SetConversationPaperTransparency(false);
            RequirePaperBrush(gapHint.Background, 0xFFF7E5, "Persistent hint OFF", 255);
            panels.SetConversationPaperTransparency(true);
            RequirePaperBrush(gapHint.Background, 0xFFF7E5, "Persistent hint ON");
            Require(ReferenceEquals(hintPaint, gapHint.Background), "Hint paint must update via the same retained paper.");
            Require(OfferedHistory().Contains(latestCloud.MessageId) && gapHint.ActualHeight > 0 &&
                gapHint.Opacity == 1 && gapHint.Text.Contains("履歴欠損の可能性") && gapHint.Text.Contains("↑"),
                "Even one displayed partial history card must retain a visible scoped gap/continuation notice.");
            var beforeOlder = requests.Count;
            Invoke("ResetWheelJourney");
            WheelOnNavigation(120);
            Require(!ComposerIsOpen() && requests.Count == beforeOlder + 1 &&
                requests.Last() == (cloudId, latestCloud.MessageId),
                "Ordinary Up at the external boundary must request the genuine older anchor without opening input.");
            WheelOnNavigation(120);
            Invoke("ContinueOwnedWheel", Enum.Parse(type.Assembly.GetType("HagoromoChan.Desktop.ScrollGestureTarget")!, "Navigation"), 120);
            Require(!ComposerIsOpen() && requests.Count == beforeOlder + 1,
                "While the same older anchor is pending, repeated Up including a retained route cannot duplicate the request or open input.");
            Invoke("OpenBoth");
            Layout("external draft retained after boundary request");
            var oldCloud = new CloudCachedMessage("cloud-fixture-old", cloudId,
                new("remote-old", "user", "以前の質問", DateTimeOffset.UnixEpoch.AddMinutes(2),
                    DateTimeOffset.UnixEpoch.AddMinutes(2), 1, true, false));
            var renamedCloud = external with { Metadata = cloudMetadata with { Title = "改名後の会話" } };
            Invoke("UpdateCloudHistory", 1L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                Array.Empty<string>());
            Layout("older page added and title changed without changing draft");
            Require(Destination().ThreadId == cloudId && editor.Text == "クラウド下書き" &&
                composerTitleText.Text == "改名後の会話", "Rename/paging must use the same cloud thread.");
            Require(gapHint.Opacity == 0 || gapHint.ActualHeight == 0,
                "Resolved gap must release its persistent notice budget.");
            Invoke("RevealMessage", oldCloud.MessageId);
            Layout("external request role has no invented sender");
            var requestCard = live[oldCloud.MessageId]!;
            var requestLabel = (TextBlock)requestCard.GetType().GetProperty("Metadata")!.GetValue(requestCard)!;
            Require(requestLabel.Text.StartsWith("依頼") && !requestLabel.Text.Contains("あなた") &&
                !requestLabel.Text.Contains("羽衣ちゃん") && requestLabel.ToolTip?.ToString()?.Contains("個人名は提供元で未確認") == true,
                "A user-role external request may be sent by Dot: do not attribute it to the desktop owner.");

            Phase("Transient cloud transport recovery preserves only verified same-session navigation");
            var cloudSession = Guid.NewGuid();
            Invoke("RevealMessage", oldCloud.MessageId);
            Layout("positioned on an older external card");
            var savedAnchor = type.GetField("_anchorId", Flags)!.GetValue(panels);
            Invoke("SuspendCloudHistory", 2L, cloudSession);
            Layout("external projection hidden during local transport interruption");
            Require(Destination().ThreadId != cloudId && editor.Text != "クラウド下書き" &&
                !OfferedHistory().Any(id => id.StartsWith("cloud-fixture", StringComparison.Ordinal)),
                "Transport uncertainty must hide external bodies and detach the external draft.");
            Invoke("UpdateCloudHistory", 3L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                Array.Empty<string>());
            Require(Invoke("RestoreCloudHistory", cloudSession) is true, "The same authenticated session can resume.");
            Layout("exact external detail and draft restored");
            Require(Destination().ThreadId == cloudId && editor.Text == "クラウド下書き" &&
                Equals(type.GetField("_anchorId", Flags)!.GetValue(panels), savedAnchor),
                "Same-session recovery restores the former message anchor and cloud-specific draft.");
            Invoke("SuspendCloudHistory", 4L, cloudSession);
            Layout("second transient interruption");
            Invoke("SetDraftText", "新しい通常下書き");
            // The actual editor input is a deliberate navigation/edit intent.
            Invoke("RecordConversationInput", false);
            Invoke("UpdateCloudHistory", 5L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                Array.Empty<string>());
            Require(Invoke("RestoreCloudHistory", cloudSession) is false, "An intervening user edit prohibits automatic reselection.");
            Layout("ordinary draft remains after interrupted cloud recovery");
            Require(Destination().ThreadId != cloudId && editor.Text == "新しい通常下書き",
                "Recovery cannot redirect or overwrite a new ordinary draft.");
            Invoke("NavigateThreadTitle", cloudId, true);
            Layout("explicitly reopened external thread");
            Require(Destination().ThreadId == cloudId && editor.Text == "クラウド下書き", "Scoped draft is still retained.");
            Invoke("SuspendCloudHistory", 6L, cloudSession);
            Invoke("ClearCloudHistory", 7L);
            Invoke("UpdateCloudHistory", 8L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                Array.Empty<string>());
            Require(Invoke("RestoreCloudHistory", cloudSession) is false, "Definitive loss discards the transient checkpoint.");
            Invoke("NavigateThreadTitle", cloudId, true);
            Layout("explicit selection after definitive revocation");
            Invoke("UpdateCloudHistory", 9L, "chatgpt", "other-owner", Array.Empty<CloudConversationThread>(),
                Array.Empty<CloudCachedMessage>(), Array.Empty<CloudThreadHistoryState>(), Array.Empty<string>());
            Invoke("UpdateCloudHistory", 8L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, Array.Empty<CloudThreadHistoryState>(), Array.Empty<string>());
            Layout("a stale prior-account callback is ignored");
            Require((int)type.GetProperty("CombinedUnreadCount", Flags)!.GetValue(panels)! == 0,
                "Prior-account unread may not remain visible.");
            Require(Destination().ThreadId != cloudId && editor.Text != "クラウド下書き" &&
                !OfferedHistory().Any(id => id.StartsWith("cloud-fixture", StringComparison.Ordinal)),
                "An obsolete account snapshot must not show its history or draft.");
            bool foreignRejected = false;
            try
            {
                var foreign = renamedCloud with
                {
                    Metadata = renamedCloud.Metadata with
                    {
                        Identity = cloudIdentity with { AccountScope = "other-owner" }
                    }
                };
                Invoke("UpdateCloudHistory", 10L, "chatgpt", "other-owner", new[] { foreign },
                    Array.Empty<CloudCachedMessage>(), Array.Empty<CloudThreadHistoryState>(), Array.Empty<string>());
            }
            catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException)
            {
                foreignRejected = true;
            }
            Require(foreignRejected, "A local thread UUID cannot be rebound to another account.");
            Invoke("UpdateCloudHistory", 10L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                Array.Empty<string>());
            Invoke("NavigateThreadTitle", cloudId, true);
            Layout("returning to the authorized original account");
            Require(Destination().ThreadId == cloudId && editor.Text == "クラウド下書き",
                "The original scoped cloud draft remains available.");
            Phase("Unread outside the verified history window");
            var hiddenCloud = new CloudCachedMessage("cloud-fixture-hidden", cloudId,
                new("remote-hidden", "assistant", "範囲外の既知回答", DateTimeOffset.UnixEpoch.AddMinutes(1),
                    DateTimeOffset.UnixEpoch.AddMinutes(1), 0, true, true));
            var hiddenUnread = new CloudUnreadOutsideRange(cloudId, 1, hiddenCloud.MessageId, hiddenCloud.Entry.CreatedAt);
            Invoke("UpdateCloudHistoryWithUnread", 10L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, true, null) },
                new[] { hiddenCloud.MessageId }, new[] { hiddenUnread });
            Layout("hidden unread counts but is not a fabricated history card");
            Require((int)type.GetProperty("CombinedUnreadCount", Flags)!.GetValue(panels)! == 1 &&
                !OfferedHistory().Contains(hiddenCloud.MessageId), "Hidden persisted unread counts without a fake row.");
            var cloudReads = new List<string>();
            Action<IReadOnlyList<string>> observeCloudRead = ids => cloudReads.AddRange(ids);
            type.GetEvent("CloudHistoryRead", Flags)!.GetAddMethod(true)!.Invoke(panels, [observeCloudRead]);
            Invoke("OpenUnread");
            Layout("unread button requests exact current older boundary");
            Require(requests.Last() == (cloudId, oldCloud.MessageId) && cloudReads.Count == 0,
                "Locating an outside-range unread must request an actual anchor and not mark any message read.");
            Invoke("UpdateCloudHistoryWithUnread", 10L, "chatgpt", "owner-fixture", new[] { renamedCloud },
                new[] { hiddenCloud, oldCloud, latestCloud }, new[] { new CloudThreadHistoryState(cloudId, false, false, null) },
                new[] { hiddenCloud.MessageId }, Array.Empty<CloudUnreadOutsideRange>());
            Layout("exact target arrives, no automatic read");
            Require(Equals(anchor.GetValue(panels), hiddenCloud.MessageId) && OfferedHistory().Contains(hiddenCloud.MessageId) &&
                cloudReads.Count == 0 && (int)type.GetProperty("CombinedUnreadCount", Flags)!.GetValue(panels)! == 1,
                "The same real unread is now locatable once without consuming it.");
            Phase("Large cloud catalog with missing latest-message metadata");
            Invoke("CloseThread");
            var missingTimes = Enumerable.Range(1, 388).Select(i => new CloudConversationThread($"fixture-provisional-{i}",
                cloudMetadata with { Identity = cloudIdentity with { ConversationId = $"missing-time-{i}" },
                    Title = null, LatestMessageAt = null, LatestExcerpt = null,
                    SourceUpdatedAt = DateTimeOffset.UnixEpoch.AddMinutes(10 + i) })).ToArray();
            var wholeCatalog = missingTimes.Append(renamedCloud).ToArray();
            Invoke("UpdateCloudHistory", 10L, "chatgpt", "owner-fixture", wholeCatalog,
                Array.Empty<CloudCachedMessage>(), Array.Empty<CloudThreadHistoryState>(), Array.Empty<string>());
            Invoke("SelectLatest");
            Layout("unopened recent conversation is directly visible without reading its history");
            var recentUnknown = missingTimes[^1].ThreadId;
            Require(Invoke("IsOfferedHistoryRow", "thread:" + recentUnknown) is true,
                "Recent provisional list ordering must keep metadata-only cloud conversations accessible.");
            var catalogProjection = (Array)type.GetField("_history", Flags)!.GetValue(panels)!;
            Require(catalogProjection.Cast<object>().Count(row => row.GetType().GetProperty("CloudThread")!.GetValue(row) is not null) == 389,
                "The full metadata catalog, not only conversations with history, must enter SSP thread-list projection.");
            Invoke("NavigateThreadTitle", recentUnknown, true);
            Layout("unopened provisional conversation remains directly selectable");
            Require(Destination().ThreadId == recentUnknown && requests.Last() == (recentUnknown, (string?)null),
                "A metadata-only list row opens the exact external conversation and requests only its history.");
            type.GetEvent("CloudHistoryRead", Flags)!.GetRemoveMethod(true)!.Invoke(panels, [observeCloudRead]);
            type.GetEvent("CloudHistoryRequested", Flags)!.GetRemoveMethod(true)!.Invoke(panels, [requestObserver]);
            Console.WriteLine("PASS cloud thread view: metadata, lazy history and scope guard");

            Console.WriteLine("PASS conversation layout: history rendering, navigation and editable draft");
        }
        finally
        {
            Invoke("PrepareForShutdown");
            if (window.IsLoaded) window.Close();
            if (owner.IsVisible) owner.Close();
        }
    }

    private static void CheckLocalMotionResources()
    {
        var assembly = typeof(App).Assembly;
        Require(MotionPatternCoverage.LocalPatternsMatch(), "all local-action sheets and cell geometry are mapped");
        Require(MotionPatternCoverage.PreviewPatternsMatch() && MotionPatternCoverage.PosePatternsMatch(),
            "all motion preview and pose patterns have reviewed expectations");
        MotionPatternCoverage.AssertMotionDefinitions();
        var keys = LocalMotionCells.StandardKeys;
        // The WPF wildcard resource declaration must not allow an additional
        // unregistered local-action sheet to escape the independent inventory.
        using (var resources = assembly.GetManifestResourceStream("HagoromoChan.Desktop.g.resources"))
        {
            Require(resources is not null, "the compiled WPF resource inventory is available");
            using var reader = new System.Resources.ResourceReader(resources!);
            var entries = reader.GetEnumerator();
            var sheetKeys = new List<string>();
            const string prefix = "assets/localactions/";
            while (entries.MoveNext())
                if (entries.Key is string key && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    key.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    sheetKeys.Add(key[prefix.Length..^4]);
            Require(MotionPatternCoverage.ResourcePatternsMatch(sheetKeys), "all embedded local-action sheets are mapped");
        }
        var uri = new Uri("pack://application:,,,/HagoromoChan.Desktop;component/Assets/Mascot.png");
        var original = new BitmapImage(uri);
        var cleanDirectory = Directory.CreateTempSubdirectory("local-action-art-test-");
        try
        {
            var artwork = new CharacterReactionArtwork(original, cleanDirectory.FullName, bundledArtwork: true);
            var idle = (DrawingImage)artwork.RestingImage;
            var restingBody = (ImageDrawing)((DrawingGroup)idle.Drawing).Children[1];
            var standing = (BitmapSource)restingBody.ImageSource;
            // The live startup path warms all six Drawings before its clock.
            artwork.PrepareStandardLocalMotion(LocalMotionCells.Startup);
            Require(ReferenceEquals(idle,artwork.RestingImage), "preparing startup artwork cannot change the resting pose");
            for (int cell=0;cell<6;cell++)
                Require(ReferenceEquals(artwork.Frame(LocalMotionCells.Startup,0d,0d,0d,cell),
                    artwork.Frame(LocalMotionCells.Close,0d,0d,0d,cell)),"both bow keys must use the same cached standard DrawingImage");
            var standingWaist = ReadWaistPixels(standing);
            var standingEyeX = IrisCenterX(standing);
            var standingHead = CuriosityHeadGeometry(standing);
            foreach (var key in keys)
            for (var cell = 0; cell < (key is "context-confusion" or "startup-bow" ? 6 : key is "peek-left" or "peek-right" ? 5 : key is "waving" or "jumping" ? 8 : key == "look-continuity" ? 13 : key == "failed" ? 10 : 3); cell++)
            {
                var image = (DrawingImage)artwork.Frame(key, 0d, 0d, 0d, cell);
                Require(!ReferenceEquals(image, idle), $"unexpected fallback for {key}/{cell}");
                var child = (ImageDrawing)((DrawingGroup)image.Drawing).Children[1];
                var crop = (CroppedBitmap)child.ImageSource;
                Require(crop.SourceRect == new Int32Rect(288 * cell, 0, 288, key == "jumping" ? 408 : 368), $"wrong source cell {key}/{cell}");
                var curiosity = key is "peek-left" or "peek-right";
                // The M124 hold raises one sleeve; its exact feet/hem stay
                // fixed. The six-cell full-frame redraw keeps its independent
                // silhouette check. All other local cells retain strict waist.
                if (key == "waving")
                    Require(WaveFixedBodyMatches(WavePixels(standing),WavePixels(crop)),
                        $"wave must preserve fixed head, central belt/body and supporting feet: {key}/{cell}");
                else if (key == "failed")
                    Require(FailedPixels(standing).AsSpan(326*288*4).SequenceEqual(FailedPixels(crop).AsSpan(326*288*4)),
                        $"failed support legs and shoes remain the same: {cell}");
                else if (curiosity && cell == 1)
                    Require(ReadWaistPixels(standing, 326).AsSpan().SequenceEqual(ReadWaistPixels(crop, 326)),
                        $"curiosity hold must keep exact feet and hem anchor: {key}");
                else if (key == "context-confusion")
                    Require(AlphaOverlap(standingWaist, ReadWaistPixels(crop)) >= .84,
                        $"full-frame confusion redraw must preserve the lower-body footprint: {cell}");
                else if (key != "jumping")
                    Require(standingWaist.AsSpan().SequenceEqual(ReadWaistPixels(crop)),
                        $"waist, belt and lower body must match the same standing cell: {key}/{cell}");
                if (curiosity)
                {
                    // M124's short in-plane tilt preserves the model. Width,
                    // head-region alpha area and the distance between green-eye
                    // landmarks do not demand a fixed crown or body pixels.
                    // Position is separately constrained by the existing gaze/
                    // head-center/foot-anchor checks.
                    var model = CuriosityHeadGeometry(crop);
                    Require(Math.Abs(model.Width / standingHead.Width - 1) <= .035 &&
                        Math.Abs(model.Area / standingHead.Area - 1) <= .035 &&
                        Math.Abs(model.IrisSeparation / standingHead.IrisSeparation - 1) <= .06,
                        $"curiosity head model size {key}/{cell}: {model}");
                    var shift = IrisCenterX(crop) - standingEyeX;
                    var headShift = HeadCenterX(crop) - HeadCenterX(standing);
                    var towardsWindow = key == "peek-left" ? -shift : shift;
                    if (cell is 0 or 3)
                        Require(towardsWindow is > 1 and < 12,
                            $"{key} gaze goes toward window without reverse anticipation or thrust: {cell}/{shift:F2} px");
                    else
                        Require(Math.Abs(shift) < (cell is 1 or 4 ? .5 : 3), $"{key} return and greeting gaze must face the person: {shift:F2} px");
                    Require(Math.Abs(headShift) < (cell is 1 or 4 ? .5 : 3),
                        $"{key} neck tilt must not translate head: {cell}/{headShift:F2} px");
                }
                var scale = child.Rect.Width / 288;
                Require(Math.Abs(child.Rect.X + 144 * scale - original.PixelWidth / 2.0) < .001 &&
                    Math.Abs(child.Rect.Y + (key == "jumping" ? 400 : 360) * scale - (original.PixelHeight - 8 * scale)) < .001,
                    $"foot anchor mismatch: {key}/{cell}");
            }
            foreach (var height in new[] { 120d, 180d, 260d })
            foreach (var dpiScale in new[] { 1d, 1.25, 1.5, 2d })
            {
                // CheckPlacement uses the integer-pixel window width as well as height.
                var widthPixels = Math.Floor(height * dpiScale * original.PixelWidth / original.PixelHeight);
                artwork.SetDisplayScale(Math.Min(widthPixels / original.PixelWidth, height * dpiScale / original.PixelHeight));
                var neutral = (DrawingImage)artwork.RestingImage;
                if (height == 260 && dpiScale == 1)
                    CheckConversationRestFrames(artwork, neutral, original);
                var expected = RenderMascotPixels(neutral, original, height, dpiScale, lowerBodyOnly: true);
                Require(expected.Any(value => value != 0), "the resting lower-body comparison is not blank");
                foreach (var key in keys)
                for (var cell = 0; cell < (key is "context-confusion" or "startup-bow" ? 6 : key is "peek-left" or "peek-right" ? 5 : key is "waving" or "jumping" ? 8 : key == "look-continuity" ? 13 : key == "failed" ? 10 : 3); cell++)
                {
                    var gesture = (DrawingImage)artwork.Frame(key, 0d, 0d, 0d, cell);
                    var neutralBody = (ImageDrawing)((DrawingGroup)neutral.Drawing).Children[1];
                    var gestureBody = (ImageDrawing)((DrawingGroup)gesture.Drawing).Children[1];
                    var a = neutralBody.Rect;
                    var b = gestureBody.Rect;
                    double pad = key == "jumping" ? b.Width * 40 / 288 : 0;
                    Require(Math.Abs(a.X - b.X) < .001 && Math.Abs(a.Y - (b.Y + pad)) < .001 &&
                        Math.Abs(a.Width - b.Width) < .001 && Math.Abs(a.Height - (b.Height - pad)) < .001,
                        $"rest/gesture drawing placement differs at {height}/{dpiScale}, {key}/{cell}");
                    var curiosityHold = cell == 1 && key is ("peek-left" or "peek-right");
                    var rendered = RenderMascotPixels(gesture, original, height, dpiScale, lowerBodyOnly: true);
                    if (key == "waving")
                    {
                        // The arm and sleeve legitimately move in the former
                        // broad lower-body comparison. Maintain the independently
                        // fixed native support region and exact rendered sole tail.
                        var footTail = (int)Math.Floor(height*dpiScale*original.PixelWidth/original.PixelHeight)*4*
                            (int)Math.Ceiling(height*dpiScale*.05);
                        Require(footTail>0 && footTail<=expected.Length &&
                            expected.AsSpan(expected.Length-footTail).SequenceEqual(rendered.AsSpan(rendered.Length-footTail)),
                            $"wave rendered support differs at {height}/{dpiScale}/{cell}");
                    }
                    else if (key == "failed")
                    {
                        int bottom=(int)Math.Ceiling(height*dpiScale)*92/100*(int)widthPixels*4;
                        Require(RenderMascotPixels(neutral,original,height,dpiScale).AsSpan(bottom)
                            .SequenceEqual(RenderMascotPixels(gesture,original,height,dpiScale).AsSpan(bottom)),
                            $"failed rendered planted shoes differ at {height}/{dpiScale}/{cell}");
                    }
                    else if (key == "context-confusion")
                    {
                        var renderedLower = RenderMascotPixels(gesture, original, height, dpiScale, lowerBodyOnly: true);
                        Require(AlphaOverlap(expected, renderedLower) >= .84,
                            $"full-frame confusion rendered feet lose stable footprint at {height}/{dpiScale}, {cell}");
                    }
                    else if (key != "jumping")
                    {
                        var expectedAnchor = curiosityHold
                            ? RenderMascotPixels(neutral, original, height, dpiScale, footOnly: true) : expected;
                        Require(expectedAnchor.AsSpan().SequenceEqual(RenderMascotPixels(gesture, original, height, dpiScale,
                            lowerBodyOnly: !curiosityHold, footOnly: curiosityHold)),
                            $"rest/gesture rendered foot pixels differ at {height}/{dpiScale}, {key}/{cell}");
                    }
                    if(height==260 && dpiScale==1 && key is ("peek-left" or "peek-right"))
                    {
                        var restModel=CuriosityRenderedHead(RenderMascotPixels(neutral,original,height,dpiScale),(int)widthPixels);
                        var drawModel=CuriosityRenderedHead(RenderMascotPixels(gesture,original,height,dpiScale),(int)widthPixels);
                        Require(Math.Abs(drawModel.Width/restModel.Width-1)<=.05 &&
                            Math.Abs(drawModel.Area/restModel.Area-1)<=.05,
                            $"curiosity actual 260-height rendered head scale {key}/{cell}");
                    }
                }
            }
        }
        finally { cleanDirectory.Delete(true); }
        Console.WriteLine("PASS local-action exact WPF resource, crop and anchor for every drawn cell");
    }

    private static void CheckWorkActivityResources()
    {
        // Independent expected group sizes and authored geometry.
        var expectedGroups = new (string Key, int Count)[]
        {
            ("takeout", 7), ("reading", 5), ("onehand", 6), ("writing", 5), ("magic", 4), ("bridges", 4)
        };
        using (var resource = typeof(App).Assembly.GetManifestResourceStream("HagoromoChan.Desktop.g.resources"))
        {
            Require(resource is not null, "work activity resource stream");
            using var reader = new System.Resources.ResourceReader(resource!);
            var names = reader.Cast<System.Collections.DictionaryEntry>().Select(e => e.Key).OfType<string>()
                .Where(k => k.StartsWith("assets/workactivity/") && k.EndsWith(".png")).Select(k => k[20..^4]);
            Require(MotionPatternCoverage.CoversExactly(names, expectedGroups.Select(g => g.Key)), "exact six work atlases");
        }
        var original = BundledReactionDrawing.LoadBitmap("Mascot.png");
        var neutral = new FormatConvertedBitmap(new CroppedBitmap(BundledReactionDrawing.LoadBitmap("MascotReactions.png"),
            new Int32Rect(0,0,288,368)), PixelFormats.Pbgra32, null, 0);
        var artwork = new BundledReactionDrawing(original);
        artwork.SetDisplayScale(260d / original.PixelHeight);
        var images = new List<BitmapSource> { neutral };
        var painted = new List<byte[]> { RenderMascotPixels(artwork.RestingImage, original, 260, 1) };
        var landmarks = new List<(double X,double Y,int Area)> { (139.18,115.55,25235) };
        var cell = 1;
        foreach (var (key, count) in expectedGroups)
        {
            var atlas = BundledReactionDrawing.LoadBitmap($"WorkActivity/{key}.png");
            Require(atlas.PixelWidth == count * 288 && atlas.PixelHeight == 368, "work atlas dimensions");
            for (var column = 0; column < count; column++, cell++)
            {
                var drawing = (DrawingImage)artwork.Frame("work-activity", 0, 0, 0, cell);
                var body = (ImageDrawing)((DrawingGroup)drawing.Drawing).Children[1];
                var crop = (CroppedBitmap)body.ImageSource;
                Require(crop.SourceRect == new Int32Rect(column * 288,0,288,368), $"work cell mapping {cell}");
                var native = new FormatConvertedBitmap(crop, PixelFormats.Pbgra32, null, 0);
                images.Add(native);
                // Registration is geometric, not pixel identity. Head pitch,
                // hair overlap, sleeves and body lean are deliberately animated.
                var rgba = PoseRegionPixels(native, new Int32Rect(0,0,288,368));
                int bottom = -1, headMin=288, headMax=-1, headCount=0, headX=0, headY=0, footCount=0, footX=0;
                int support=0;
                for (int y=0; y<368; y++) for (int x=0; x<288; x++)
                {
                    int at=(y*288+x)*4;
                    var alpha=rgba[at+3];
                    if (alpha>=128)
                    {
                        bottom=y;
                        if(y<180){headMin=Math.Min(headMin,x); headMax=Math.Max(headMax,x);headCount++;headX+=x;headY+=y;}
                        if(y>=350){footCount++;footX+=x;}
                        if(x>=65 && x<120 && y>=225 && y<267 &&
                            rgba[at+2]<190 && rgba[at+1]>180 && rgba[at]>190 &&
                            rgba[at+1]-rgba[at+2]>30) support++;
                    }
                    if (x==0 || y==0 || x==287 || y==367) Require(alpha==0,$"work transparent border {cell}");
                }
                Require(bottom>=357 && bottom<=361 && footCount>0 && Math.Abs((double)footX/footCount-144)<=3,
                    $"work planted foot/root {cell}");
                Require(headCount>=23800 && headCount<=26500 && headMax-headMin+1>=216 && headMax-headMin+1<=240,
                    $"work head model silhouette {cell}");
                landmarks.Add(((double)headX/headCount,(double)headY/headCount,headCount));
                bool usesSupport=cell is >=13 and <=27 or 31;
                Require(usesSupport ? support>=24 : support==0,$"work free roller support {cell}/{support}");
                var scale = body.Rect.Width/288;
                Require(Math.Abs(body.Rect.X+144*scale-original.PixelWidth/2d)<.001 &&
                    Math.Abs(body.Rect.Y+360*scale-(original.PixelHeight-8*scale))<.001,
                    $"work shared drawing anchor {cell}");
                var pixels = RenderMascotPixels(drawing,original,260,1);
                Require(pixels.Any(b=>b!=0),"work rendered output nonblank");
                painted.Add(pixels);
            }
        }
        Require(cell==32,"work cell inventory exact");
        // Body and face must move where the performance calls for it.
        Require(PoseRegionDifferences(images[1],images[2],new(0,201,288,129))>300 &&
            PoseRegionDifferences(images[7],images[8],new(0,0,288,190))>1000,
            "reach/body and reading head pitch deliberately animate");
        var blinkArea = new Int32Rect(90,150,116,43);
        var before=PoseRegionPixels(images[8],new(0,0,288,368));
        var after=PoseRegionPixels(images[12],new(0,0,288,368));
        int changed=0;
        for(int i=0;i<before.Length;i+=4)
        {
            if(before.AsSpan(i,4).SequenceEqual(after.AsSpan(i,4)))continue;
            var px=(i/4)%288;var py=(i/4)/288;
            Require(px>=blinkArea.X && px<blinkArea.X+blinkArea.Width &&
                py>=blinkArea.Y && py<blinkArea.Y+blinkArea.Height,
                "blink deliberately retains the already settled read pose");
            changed++;
        }
        Require(changed>0,"blink genuine action");
        // Every approved direction uses the same real drawable frame mapping.
        foreach(var key in new[]{"work-research","work-transitions"})
        {
            var motion=CharacterReactionState.PreviewMotions[key];
            int previous=0;
            for(long time=0;time<motion.Timeline.Duration;time++)
            {
                var index=motion.Timeline.Cell(time);
                if(index==previous)continue;
                var next=motion.Timeline.ShowsResting(time)?0:index;
                var prev=landmarks[Math.Max(0,previous)]; var current=landmarks[next];
                Require(Math.Abs(prev.X-current.X)<=13 && Math.Abs(prev.Y-current.Y)<=5 &&
                    Math.Abs(prev.Area-current.Area)<=1600,$"work consecutive head registration {key}/{previous}->{next}");
                previous=next;
                if(motion.Timeline.ShowsResting(time))break;
                var rendered=RenderMascotPixels(artwork.Frame(motion.Artwork,motion.Timeline.Progress(time),0,0,index),original,260,1);
                Require(rendered.AsSpan().SequenceEqual(painted[index]),$"work preview maps real cell {key}/{index}");
            }
        }
        Console.WriteLine("PASS work activity atlas mapping, model/root registration, continuous poses, directed transitions and 260-height preview frames");
    }

    private static void CheckConversationRestFrames(CharacterReactionArtwork artwork, DrawingImage resting, BitmapSource original)
    {
        var frontPixels = RenderMascotPixels(resting, original, 260, 1);
        var down = (DrawingImage)artwork.Frame("look", 1d, 0d, 1d, -1);
        var downPixels = RenderMascotPixels(down, original, 260, 1);
        Require(!frontPixels.AsSpan().SequenceEqual(downPixels), "the standing and down-gaze references must differ");
        foreach (var opening in new[] { true, false })
        {
            var state = new CharacterReactionState(customArtwork: false);
            state.ConversationChanged(!opening, opening, 0L, true, true, 0d);
            byte[] PixelsAt(long ms)
            {
                state.ObserveCursor((0d, 1d));
                var frame = state.Sample(ms);
                var image = artwork.Frame(frame.Artwork, frame.ArtworkProgress, frame.GazeX, frame.GazeY, frame.ArtworkCell);
                return RenderMascotPixels(image, original, 260, 1);
            }

            var drawn=opening ? 980 : 1020;
            Require(!PixelsAt(drawn-1).AsSpan().SequenceEqual(frontPixels), "the return drawing is still visible before rest");
            foreach (var ms in new[] { drawn, drawn+65, drawn+265, drawn+499 })
                Require(PixelsAt(ms).AsSpan().SequenceEqual(frontPixels),
                    $"the full character-click {(opening ? "open" : "close")} image must face front at {ms} ms");
            Require(PixelsAt(drawn+500).AsSpan().SequenceEqual(frontPixels) &&
                    PixelsAt(drawn+680).AsSpan().SequenceEqual(downPixels),
                "the nearby cursor turns the character from front to down after the neutral rest");
        }
    }

    private static (double Width,double Area) CuriosityRenderedHead(byte[] pixels,int width)
    {
        // 530:780 viewport, 176x260 at standard size, width-limited 288x368
        // cell. The native y<180 head band ends near output row 145.
        int xmin=width,xmax=-1,count=0;
        for(int y=0;y<145;y++)for(int x=0;x<width;x++)
            if(pixels[(y*width+x)*4+3]>=128){count++;xmin=Math.Min(xmin,x);xmax=Math.Max(xmax,x);}
        Require(count>1000,"curiosity rendered head is visible");
        return (xmax-xmin+1,count);
    }

    private static (double Width, double Area, double IrisSeparation) CuriosityHeadGeometry(BitmapSource source)
    {
        var pixels = PoseRegionPixels(new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0),
            new Int32Rect(0, 0, 288, 180));
        // The source is converted to BGRA32 above. Silhouette uses alpha;
        // green iris landmarks are selected from nearly opaque face pixels.
        int x0=288, x1=-1, count=0, nl=0, nr=0;
        long lx=0, ly=0, rx=0, ry=0;
        for (int y=0;y<180;y++) for(int x=0;x<288;x++)
        {
            int i=(y*288+x)*4; byte a=pixels[i+3];
            if(a>=128){count++;x0=Math.Min(x0,x);x1=Math.Max(x1,x);}
            var b=pixels[i];var g=pixels[i+1];var r=pixels[i+2];
            if(y<103||y>=172||x<40||x>=251||a<=210||
                g<=1.04*r||g<=1.2*b||g<=58||r<=40) continue;
            if(x<146){nl++;lx+=x;ly+=y;}else{nr++;rx+=x;ry+=y;}
        }
        Require(count>10000 && nl>=40 && nr>=40,"curiosity head and both irises visible");
        var dx=(double)rx/nr-(double)lx/nl;
        var dy=(double)ry/nr-(double)ly/nl;
        return (x1-x0+1,count,Math.Sqrt(dx*dx+dy*dy));
    }

    private static double IrisCenterX(BitmapSource source)
    {
        // Select both green irises within the face area of a native 288 x 368 cell.
        var face = new Int32Rect(40, 103, 211, 69);
        var bitmap = source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = face.Width * 4;
        var pixels = new byte[stride * face.Height];
        bitmap.CopyPixels(face, pixels, stride, 0);
        var count = 0;
        var sumX = 0;
        for (var y = 0; y < face.Height; y++)
        for (var x = 0; x < face.Width; x++)
        {
            var offset = y * stride + x * 4;
            var b = pixels[offset];
            var g = pixels[offset + 1];
            var r = pixels[offset + 2];
            if (pixels[offset + 3] > 210 && g > 1.04 * r && g > 1.2 * b && g > 58 && r > 40)
            {
                count++;
                sumX += face.X + x;
            }
        }
        Require(count >= 100, $"too few iris pixels for a reliable center: {count}");
        return (double)sumX / count;
    }

    private static double HeadCenterX(BitmapSource source)
    {
        var bitmap = source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var band = new Int32Rect(0, 35, 288, 150);
        var stride = band.Width * 4;
        var pixels = new byte[stride * band.Height];
        bitmap.CopyPixels(band, pixels, stride, 0);
        int count = 0; long sum = 0;
        for (int y = 0; y < band.Height; y++)
        for (int x = 0; x < band.Width; x++)
            if (pixels[y * stride + x * 4 + 3] > 220) { count++; sum += x; }
        Require(count > 10000, "head silhouette is not blank");
        return (double)sum / count;
    }

    private static byte[] ReadWaistPixels(BitmapSource source, int beltTop = 222)
    {
        // y=222 is one pixel above the belt; y=326 isolates the exact hem/feet
        // under the newly authored raised sleeve in the conversation-open hold.
        var bitmap = source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bitmap.PixelWidth * 4;
        var height = bitmap.PixelHeight - beltTop;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(new Int32Rect(0, beltTop, bitmap.PixelWidth, height), pixels, stride, 0);
        return pixels;
    }

    // Independent native 288x368 eye mask, not derived from the product's
    // pixel-writing loop or from the resulting differences.
    private static readonly Int32Rect[] ExpectedBlinkEyes =
        [new(98, 127, 41, 38), new(146, 124, 54, 41)];

    private static bool InExpectedBlinkEye(int x, int y) =>
        ExpectedBlinkEyes.Any(rect => x >= rect.X && x < rect.X + rect.Width &&
            y >= rect.Y && y < rect.Y + rect.Height);

    private static ImageDrawing BlinkSourceDrawing(ImageSource image)
    {
        var group = (image as DrawingImage)?.Drawing as DrawingGroup;
        var images = group?.Children.OfType<ImageDrawing>().ToArray();
        Require(images is { Length: 1 } && images[0].ImageSource is BitmapSource,
            "Blink fixture must use one registered bitmap drawing.");
        return images![0];
    }

    private static byte[] BlinkSourcePixels(BitmapSource bitmap)
    {
        Require(bitmap.PixelWidth == 288 && bitmap.PixelHeight == 368, "Blink native source dimensions changed.");
        var pixels = new byte[288 * 368 * 4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0).CopyPixels(pixels, 288 * 4, 0);
        return pixels;
    }

    private static DrawingImage BlinkReferenceDrawing(DrawingImage baseline, ImageDrawing source,
        BitmapSource bitmap)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, baseline.Drawing.Bounds);
            context.DrawImage(bitmap, source.Rect);
        }
        var drawing = new DrawingImage(group);
        drawing.Freeze();
        return drawing;
    }

    private static string BlinkPixelDifference(byte[] expected, byte[] actual, int width,
        Func<int, int, bool> allowed, out bool changedOnlyInside)
    {
        Require(expected.Length == actual.Length && expected.Length % (width * 4) == 0,
            "Blink pixel comparison dimensions changed.");
        int changed = 0, outside = 0, maxOutsideDelta = 0;
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        int outsideLeft = int.MaxValue, outsideTop = int.MaxValue, outsideRight = -1, outsideBottom = -1;
        for (int i = 0; i < expected.Length; i += 4)
        {
            int delta = 0;
            for (int channel = 0; channel < 4; channel++)
                delta = Math.Max(delta, Math.Abs(expected[i + channel] - actual[i + channel]));
            if (delta == 0) continue;
            var pixel = i / 4;
            int x = pixel % width, y = pixel / width;
            changed++;
            left = Math.Min(left, x); top = Math.Min(top, y);
            right = Math.Max(right, x); bottom = Math.Max(bottom, y);
            if (allowed(x, y)) continue;
            outside++;
            outsideLeft = Math.Min(outsideLeft, x); outsideTop = Math.Min(outsideTop, y);
            outsideRight = Math.Max(outsideRight, x); outsideBottom = Math.Max(outsideBottom, y);
            maxOutsideDelta = Math.Max(maxOutsideDelta, delta);
        }
        changedOnlyInside = changed > 0 && outside == 0;
        string Bounds(int count, int l, int t, int r, int b) =>
            count == 0 ? "none" : $"[{l},{t}..{r},{b}]";
        return $"changed={changed} bbox={Bounds(changed, left, top, right, bottom)} " +
            $"outside={outside} outsideBBox={Bounds(outside, outsideLeft, outsideTop, outsideRight, outsideBottom)} maxOutsideDelta={maxOutsideDelta}";
    }

    private static int UnexplainedBlinkFormatPixels(byte[] baseline, byte[] normalized, byte[] actual, int width,
        Func<int, int, bool> allowed)
    {
        Require(baseline.Length == normalized.Length && baseline.Length == actual.Length &&
            baseline.Length % (width * 4) == 0, "Blink format-control dimensions changed.");
        int unexplained = 0;
        for (int i = 0; i < baseline.Length; i += 4)
        {
            var pixel = i / 4;
            if (allowed(pixel % width, pixel / width)) continue;
            for (int channel = 0; channel < 4; channel++)
                if (actual[i + channel] - baseline[i + channel] != normalized[i + channel] - baseline[i + channel])
                {
                    unexplained++;
                    break;
                }
        }
        return unexplained;
    }

    // Independently marked anatomical regions of the original eye. The upper
    // pupil must be covered by skin, not dimmed. The visible lower iris remains
    // the exact original pixels; the relocated upper lash is distinctly dark.
    private static bool HalfLidPhysicallyOccludes(byte[] open, byte[] half)
    {
        if (open.Length != 288*368*4 || half.Length != open.Length) return false;
        foreach (var area in new[] { new Int32Rect(114,135,12,8), new Int32Rect(166,134,12,8) })
        {
            int count = 0;
            for (int y=area.Y;y<area.Y+area.Height;++y)
            for (int x=area.X;x<area.X+area.Width;++x)
            {
                int i=(y*288+x)*4;
                int b=half[i],g=half[i+1],r=half[i+2];
                if(r>205 && g>165 && b>128 && r-g<80 && g-b<60 && half[i+3]>245) ++count;
            }
            if(count<90) return false;
        }
        foreach (var area in new[] { new Int32Rect(115,151,12,6),new Int32Rect(166,151,12,6) })
            for (int y=area.Y;y<area.Y+area.Height;++y)
                if (!open.AsSpan((y*288+area.X)*4,area.Width*4).SequenceEqual(
                    half.AsSpan((y*288+area.X)*4,area.Width*4))) return false;
        foreach (var area in new[] { new Int32Rect(109,145,20,4),new Int32Rect(163,144,21,5) })
        {
            int count=0;
            for(int y=area.Y;y<area.Y+area.Height;++y)
            for(int x=area.X;x<area.X+area.Width;++x)
            {
                int i=(y*288+x)*4;
                if(half[i+2]<85 && half[i+1]<65 && half[i]<65 && half[i+3]>245) ++count;
            }
            if(count<20)return false;
        }
        return true;
    }

    private static byte[] LegacyBlinkComposite(byte[] open, byte[] closed, double level)
    {
        // Negative control uses the actual previous algorithm, not a fabricated
        // white or blank image: the two drawn poses are mixed at 48 percent.
        var result=(byte[])open.Clone();
        foreach (var area in ExpectedBlinkEyes)
        for(int y=area.Y;y<area.Y+area.Height;++y)
        for(int x=area.X;x<area.X+area.Width;++x)
        {
            var edge=Math.Min(Math.Min(x-area.X,area.X+area.Width-1-x),Math.Min(y-area.Y,area.Y+area.Height-1-y));
            var strength=Math.Min(edge/5d,1)*level;
            for(int c=0;c<4;++c)
            {
                int i=(y*288+x)*4+c;
                result[i]=(byte)Math.Round(open[i]+(closed[i]-open[i])*strength);
            }
        }
        return result;
    }

    private static void CheckBlinkPreviewSequences()
    {
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing=new BundledReactionDrawing(original);
        var half=drawing.Frame(CharacterReactionState.EyeBlinkArtwork,0,0,0,0);
        var closed=drawing.Frame(CharacterReactionState.EyeBlinkArtwork,0,0,0,1);
        var rest=drawing.RestingImage;
        foreach (var (key,times,expected) in new[] {
            ("blink",new[] {0,40,130},new[] {0,1,0}),
            ("double-blink",new[] {0,40,130,180,310,345,410},new[] {0,1,0,-1,0,1,0})})
        {
            var motion=CharacterReactionState.PreviewMotions[key];
            for(int i=0;i<times.Length;++i)
            {
                var at=motion.TimelineTime(times[i]);
                var actual=motion.Timeline.ShowsResting(at)?rest:drawing.Frame(motion.Artwork,
                    motion.Timeline.Progress(at),motion.GazeX,motion.GazeY,motion.Timeline.Cell(at));
                Require(ReferenceEquals(actual,expected[i] switch {0=>half,1=>closed,_=>rest}),
                    $"{key} preview at {times[i]}ms must show expected authored lid {expected[i]}.");
            }
        }
        var legacy=CharacterReactionState.PreviewMotions["idle-blink-legacy"];
        var when=legacy.TimelineTime(0);
        var image=drawing.Frame(legacy.Artwork,legacy.Timeline.Progress(when),legacy.GazeX,legacy.GazeY,legacy.Timeline.Cell(when));
        var source=BlinkSourceDrawing(image).ImageSource as CroppedBitmap;
        Require(legacy.DurationMs==150 && source?.SourceRect==new Int32Rect(576,368,288,368),
            "Legacy preview must keep the original whole-body closed pose (not standard blink).");
    }

    private static void CheckStandardIdleBlink()
    {
        var original = BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing = new CharacterReactionArtwork(original,
            Path.Combine(Path.GetTempPath(), "hagoromo-layout-" + Guid.NewGuid()), bundledArtwork: true);
        var failures = new List<string>();
        CheckBlinkPreviewSequences();
        var legacyAtlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var legacyClosed=BlinkSourcePixels(new CroppedBitmap(legacyAtlas,new Int32Rect(576,368,288,368)));
        foreach (bool unread in new[] { false, true })
        foreach (double dpi in new[] { 1d, 1.25d })
        {
            const double height = 260;
            var label = $"unread={unread}, dpi={dpi}";
            try
            {
                drawing.SetDisplayScale(Math.Min(1, height * dpi / original.PixelHeight));
                var state = new CharacterReactionState(nextRandom: (min, _) => min,
                    idleArtworkAvailable: drawing.HasStandardIdleArtwork);
                state.ObserveStartup(true, true, 0);
                if (unread) state.SetUnread(true, 1020);
                (ImageSource Image, string Frame) Sample(long at)
                {
                    var frame = state.Sample(at);
                    return (drawing.Frame(frame.Artwork, frame.ArtworkProgress, frame.GazeX, frame.GazeY, frame.ArtworkCell),
                        $"{at}ms:{frame.Pose}/{frame.Artwork}/{frame.ArtworkCell} progress={frame.ArtworkProgress} gaze={frame.GazeX},{frame.GazeY}");
                }
                var neutral = Sample(1020);
                var half = Sample(6020);
                var closed = Sample(6060);
                var reopening = Sample(6150);
                var returned = Sample(6200);
                Require(ReferenceEquals(half.Image,reopening.Image) && ReferenceEquals(neutral.Image,returned.Image),
                    "Blink must actually return through half to its respective normal/unread rest.");
                var raster = RenderMascotPixels(neutral.Image, original, height, dpi);
                var halfRaster = RenderMascotPixels(half.Image, original, height, dpi);
                var closedRaster = RenderMascotPixels(closed.Image, original, height, dpi);
                Require(!raster.AsSpan().SequenceEqual(halfRaster) && !halfRaster.AsSpan().SequenceEqual(closedRaster),
                    "Blink neutral, in-between and closed renderings are identical.");
                int width = (int)Math.Floor(original.PixelWidth * height * dpi / original.PixelHeight);
                int rows = (int)Math.Ceiling(height * dpi);
                Require(raster.Length == rows * width * 4, "Unexpected blink raster dimensions.");
                var baseline = BlinkSourceDrawing(neutral.Image);
                var baselineBitmap = (BitmapSource)baseline.ImageSource;
                var baselinePixels = BlinkSourcePixels(baselineBitmap);
                var halfPixels=BlinkSourcePixels((BitmapSource)BlinkSourceDrawing(half.Image).ImageSource);
                var closedPixels=BlinkSourcePixels((BitmapSource)BlinkSourceDrawing(closed.Image).ImageSource);
                Require(HalfLidPhysicallyOccludes(baselinePixels,halfPixels),
                    "The half lid must occlude the upper pupil, retain the lower iris, and draw a new lash.");
                Require(!HalfLidPhysicallyOccludes(baselinePixels,LegacyBlinkComposite(baselinePixels,legacyClosed,.48)),
                    "Old translucent 48 percent blink passed the physical eyelid control.");
                Require(closedPixels.AsSpan().SequenceEqual(LegacyBlinkComposite(baselinePixels,legacyClosed,1)),
                    "The previously accepted fully closed eye must remain exact.");
                var baselineImage = (DrawingImage)neutral.Image;
                // A reference bitmap with exactly the independent native eye mask
                // is rendered with the same WPF image path, matching the filtering
                // footprint without accepting pixels elsewhere in a broad band.
                var maskPixels = new byte[baselinePixels.Length];
                for (int y = 0; y < 368; y++)
                for (int x = 0; x < 288; x++)
                    if (InExpectedBlinkEye(x, y))
                        for (int channel = 0; channel < 4; channel++)
                            maskPixels[(y * 288 + x) * 4 + channel] = 255;
                var maskBitmap = BitmapSource.Create(288, 368, baselineBitmap.DpiX, baselineBitmap.DpiY,
                    PixelFormats.Pbgra32, null, maskPixels, 288 * 4);
                var mask = RenderMascotPixels(BlinkReferenceDrawing(baselineImage, baseline, maskBitmap), original, height, dpi);
                var maskCount = mask.Where((_, i) => i % 4 == 3).Count(alpha => alpha != 0);
                Require(mask.Length == raster.Length && maskCount > 0 && maskCount < rows * width / 4,
                    "Rendered independent eye mask is unavailable or exceeds the eye footprint.");
                bool InRenderedEye(int x, int y) => mask[(y * width + x) * 4 + 3] != 0;
                // Construct the exact same native baseline pixels in the
                // format used by the synthesized blink. Native and normalized
                // comparisons allow zero changes outside the independent eye
                // mask; the actual-render delta must match this control exactly.
                var normalizedBitmap = BitmapSource.Create(288, 368, baselineBitmap.DpiX, baselineBitmap.DpiY,
                    PixelFormats.Pbgra32, null, baselinePixels, 288 * 4);
                Require(BlinkSourcePixels(normalizedBitmap).AsSpan().SequenceEqual(baselinePixels),
                    "Normalizing the baseline changed its native premultiplied pixels.");
                var normalized = RenderMascotPixels(BlinkReferenceDrawing(baselineImage, baseline, normalizedBitmap), original, height, dpi);
                foreach (var (name, sample, rendered) in new[] { ("half", half, halfRaster), ("closed", closed, closedRaster) })
                {
                    var image = BlinkSourceDrawing(sample.Image);
                    Require(image.Rect == baseline.Rect, "Blink changed the bitmap drawing bounds.");
                    var bitmap = (BitmapSource)image.ImageSource;
                    var nativeDiff = BlinkPixelDifference(baselinePixels, BlinkSourcePixels(bitmap), 288,
                        InExpectedBlinkEye, out bool nativeOk);
                    var renderDiff = BlinkPixelDifference(raster, rendered, width, InRenderedEye, out _);
                    var normalizedDiff = BlinkPixelDifference(normalized, rendered, width, InRenderedEye, out bool normalizedOk);
                    var referenceDiff = BlinkPixelDifference(raster, normalized, width, InRenderedEye, out _);
                    var unexplained = UnexplainedBlinkFormatPixels(raster, normalized, rendered, width, InRenderedEye);
                    var diagnostic = $"{label}, {name}, renderedMaskPixels={maskCount}, frames={neutral.Frame}->{sample.Frame}, " +
                        $"formats={baselineBitmap.Format}->{bitmap.Format}, rect={image.Rect}; native {nativeDiff}; " +
                        $"live {renderDiff}; normalized-baseline {normalizedDiff}; baseline-format-control {referenceDiff}; unexplainedOutside={unexplained}";
                    if (!nativeOk || !normalizedOk || unexplained != 0) failures.Add(diagnostic);
                    else
                    {
                        Console.WriteLine($"INFORMATION blink {label}, {name}: native/normalized outside=0, unexplained outside=0");
                        Console.WriteLine("DEBUG blink " + diagnostic);
                    }
                }
            }
            catch (LayoutCheckFailure ex)
            {
                failures.Add(label + ": " + ex.Message);
            }
        }
        Require(failures.Count == 0, "Blink pixel comparison failed: " + string.Join(" | ", failures));
        Console.WriteLine("PASS standard and unread idle blinks preserve the respective silhouettes and hands");
    }

    private static void CheckMotionPreviewCatalog()
    {
        var original = BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing = new BundledReactionDrawing(original);
        foreach (var motion in CharacterReactionState.PreviewMotions.Values)
        {
            bool differs = false;
            for (long at = 0; at < motion.DurationMs; at += 25)
            {
                var time = motion.TimelineTime(at);
                if (motion.Timeline.ShowsResting(time)) continue;
                var image = drawing.Frame(motion.Artwork, motion.Timeline.Progress(time), motion.GazeX,
                    motion.GazeY, motion.Timeline.Cell(time));
                differs |= !ReferenceEquals(image, drawing.RestingImage);
            }
            Require(differs || motion.Key == "rest", $"Preview always rendered neutral: {motion.Key}");
        }
        foreach (double dpi in new[] { 1d, 1.25d })
        {
            const double height = 260;
            drawing.SetDisplayScale(Math.Min(1, height * dpi / original.PixelHeight));
            var neutral = RenderMascotPixels(drawing.RestingImage, original, height, dpi);
            var left = RenderMascotPixels(drawing.LocalFrame(LocalMotionCells.GlanceLeft, 2), original, height, dpi);
            var right = RenderMascotPixels(drawing.LocalFrame(LocalMotionCells.GlanceRight, 2), original, height, dpi);
            var hairLead = RenderMascotPixels(drawing.LocalFrame(LocalMotionCells.Breeze, 0), original, height, dpi);
            var reaction = RenderMascotPixels(drawing.LocalFrame(LocalMotionCells.Breeze, 1), original, height, dpi);
            Require(!neutral.AsSpan().SequenceEqual(left) && !neutral.AsSpan().SequenceEqual(right) &&
                !left.AsSpan().SequenceEqual(right), "The two drawn glance holds must be visually distinct.");
            Require(!neutral.AsSpan().SequenceEqual(hairLead) && !hairLead.AsSpan().SequenceEqual(reaction),
                "The drawn breeze must separate the hair lead from the reaction.");
            int stride = (int)Math.Floor(original.PixelWidth * height * dpi / original.PixelHeight) * 4;
            int rows = (int)Math.Ceiling(height * dpi);
            int body = (int)(rows * .75) * stride;
            foreach (var frame in new[] { left, right, hairLead, reaction })
                Require(neutral.AsSpan(body).SequenceEqual(frame.AsSpan(body)),
                    "A drawn idle pose changed the lower-body registration.");
        }
        Console.WriteLine("PASS standard previews, drawn gaze holds and anchored breeze poses");
    }

    private static void CheckPreviewStartsUnrevealed()
    {
        Require(MotionPreviewSpec.TryParse(["--preview-motion", "blink"], out var spec) && spec is not null,
            "The ordinary blink preview is unavailable.");
        var window = new MotionPreviewWindow(spec!);
        try
        {
            var image = window.Content as Image;
            Require(window.Opacity == 0 && image is { Source: null, Height: 260 } &&
                double.IsFinite(image.Width) && image.Width > 0,
                "An unprepared or auto-sized preview could produce a visible undersized frame.");
        }
        finally { window.Close(); }
    }

    // The original full-width 115-row anchor assertion was made before the
    // approved expressive breeze cells. The neutral artwork's eyebrow/upper
    // forehead panels extend into that band, under the two sides of the fringe.
    // These fixed source-coordinate panels are the only color exceptions:
    // the top, ornament, side hair, central fringe and the entire alpha band
    // remain fixed. Do not derive the expected mask from the candidate pixels.
    private static bool InBreezeForeheadReaction(int x, int y) =>
        y >= 96 && y < 115 && ((x >= 90 && x < 140) || (x >= 150 && x < 204));

    private static byte[] PoseRegionPixels(BitmapSource source, Int32Rect region)
    {
        var stride = 4 * region.Width;
        var pixels = new byte[stride * region.Height];
        source.CopyPixels(region, pixels, stride, 0);
        return pixels;
    }

    private static int PoseRegionDifferences(BitmapSource baseline, BitmapSource frame, Int32Rect region)
    {
        var expected = PoseRegionPixels(baseline, region);
        var actual = PoseRegionPixels(frame, region);
        int count = 0;
        for (int i = 0; i < expected.Length; i += 4)
            if (!expected.AsSpan(i, 4).SequenceEqual(actual.AsSpan(i, 4))) count++;
        return count;
    }

    private static (int Fixed, int Alpha, int Reaction) BreezeCrownDifferences(byte[] baseline, byte[] frame)
    {
        const int width = 288, height = 115;
        Require(baseline.Length == width * height * 4 && frame.Length == baseline.Length,
            "The breeze crown reference must retain the complete native anchor band.");
        int fixedPixels = 0, alphaPixels = 0, reactionPixels = 0;
        for (int i = 0; i < baseline.Length; i += 4)
        {
            if (baseline[i + 3] != frame[i + 3]) alphaPixels++;
            if (baseline.AsSpan(i, 4).SequenceEqual(frame.AsSpan(i, 4))) continue;
            int pixel = i / 4;
            if (InBreezeForeheadReaction(pixel % width, pixel / width)) reactionPixels++;
            else fixedPixels++;
        }
        return (fixedPixels, alphaPixels, reactionPixels);
    }

    private static void CheckBreezeCrownControls(byte[] baseline)
    {
        // A single-bit color change at a fixed point must be detected even
        // within the lower part of the old band: central fringe, side hair
        // and ornament side. No raster tolerance is used.
        foreach (var (x, y) in new[] { (145, 50), (80, 90), (145, 104), (80, 108), (220, 108) })
        {
            var changed = (byte[])baseline.Clone();
            changed[(y * 288 + x) * 4] ^= 1;
            Require(BreezeCrownDifferences(baseline, changed) == (1, 0, 0),
                $"Breeze crown control missed a fixed color pixel at {x},{y}.");
        }
        // A legitimate color change in either forehead panel is distinct from
        // changing the silhouette there. Even inside a permitted panel an
        // alpha change must be detected.
        foreach (var (x, y) in new[] { (110, 110), (170, 108) })
        {
            var reaction = (byte[])baseline.Clone();
            var offset = (y * 288 + x) * 4;
            reaction[offset] ^= 1;
            Require(BreezeCrownDifferences(baseline, reaction) == (0, 0, 1),
                $"Breeze crown control rejected a forehead color reaction at {x},{y}.");
            reaction[offset + 3] ^= 1;
            Require(BreezeCrownDifferences(baseline, reaction) == (0, 1, 1),
                $"Breeze crown control missed an alpha change within a forehead panel at {x},{y}.");
        }
    }

    // Full-frame authored motion allows slight natural redraw/body sway.
    // Test independently specified silhouette/centroid bounds, not exact RGBA
    // equality, while all other motions retain the previous exact pixel checks.
    private static double AlphaOverlap(byte[] first, byte[] second)
    {
        Require(first.Length == second.Length && first.Length % 4 == 0, "Alpha comparison dimensions changed.");
        int intersection = 0, union = 0;
        for (int i = 3; i < first.Length; i += 4)
        {
            bool a = first[i] >= 128, b = second[i] >= 128;
            if (a && b) intersection++;
            if (a || b) union++;
        }
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static (int Count, double X, double Y, int Bottom) ConfusionRegion(byte[] pixels,
        int x0, int x1, int y0, int y1, Func<int,int,int,int,bool> predicate)
    {
        int n = 0, sx = 0, sy = 0, bottom = -1;
        for (int y = y0; y < y1; ++y)
        for (int x = x0; x < x1; ++x)
        {
            int i = (y * 288 + x) * 4;
            if (!predicate(pixels[i+2], pixels[i+1], pixels[i], pixels[i+3])) continue;
            n++; sx += x; sy += y; bottom = Math.Max(bottom, y);
        }
        return (n, n == 0 ? 0 : (double)sx/n, n == 0 ? 0 : (double)sy/n, bottom);
    }

    private static void CheckConfusionPoseAnchors(BitmapSource neutral)
    {
        var full = new Int32Rect(0, 0, 288, 368);
        var head = new Int32Rect(0,0,288,200);
        var feet = new Int32Rect(0,325,288,43);
        var baseline = PoseRegionPixels(neutral, full);
        var originalHead = PoseRegionPixels(neutral, head);
        var originalFeet = PoseRegionPixels(neutral, feet);
        var empty = new byte[baseline.Length];
        Require(AlphaOverlap(baseline, baseline) == 1 && AlphaOverlap(baseline, empty) == 0,
            "Continuity overlap controls must reject empty artwork.");
        bool Opaque(int r,int g,int b,int a) => a >= 128;
        bool Iris(int r,int g,int b,int a) => a >= 128 && g > 80 && g-r >= 8 && g-b >= 20 && r-b >= 8 && g < 240;
        bool Skin(int r,int g,int b,int a) => a >= 128 && r > 205 && g > 145 && b > 112 && r-g > 15 && r-b > 20 && g-b < 65;
        var baseHead = ConfusionRegion(baseline, 0,288,0,200,Opaque);
        var baseFeet = ConfusionRegion(baseline, 0,288,325,368,Opaque);
        var atlas = new FormatConvertedBitmap(BundledReactionDrawing.LoadBitmap("LocalActions/context-confusion.png"),
            PixelFormats.Pbgra32, null, 0);
        Require(atlas.PixelWidth == 1728 && atlas.PixelHeight == 368,
            "Confusion atlas must contain six separately drawn registered cells.");
        byte[] prior = baseline;
        var leftEyes = new List<double>(); var rightEyes = new List<double>();
        var leftHands = new List<double>(); var rightHands = new List<double>();
        var headPositions = new List<double>();
        for (int cell = 0; cell < 6; cell++)
        {
            var frame = new CroppedBitmap(atlas, new Int32Rect(cell * 288, 0, 288, 368));
            var actual = PoseRegionPixels(frame, full);
            var headRegion = ConfusionRegion(actual,0,288,0,200,Opaque);
            var feetRegion = ConfusionRegion(actual,0,288,325,368,Opaque);
            var leftEye = ConfusionRegion(actual,85,145,120,175,Iris);
            var rightEye = ConfusionRegion(actual,150,208,120,175,Iris);
            var leftHand = ConfusionRegion(actual,62,137,195,285,Skin);
            var rightHand = ConfusionRegion(actual,152,225,195,285,Skin);
            Require(AlphaOverlap(prior,actual) >= .88 && !prior.AsSpan().SequenceEqual(actual),
                $"Confusion adjacent silhouettes or distinct full drawing lost: cell {cell}.");
            Require(AlphaOverlap(originalHead,PoseRegionPixels(frame,head)) >= .90 &&
                AlphaOverlap(originalFeet,PoseRegionPixels(frame,feet)) >= .88 && feetRegion.Bottom == 359 &&
                Math.Abs(headRegion.X-baseHead.X) <= 4.0 && Math.Abs(headRegion.Y-baseHead.Y) <= 3.0 &&
                Math.Abs(feetRegion.X-baseFeet.X) <= 2.0 && Math.Abs(feetRegion.Y-baseFeet.Y) <= 2.0,
                $"Confusion head/neck registration or foot placement jumped: cell {cell}.");
            Require(cell == 4 ? leftEye.Count <= 5 && rightEye.Count <= 5 :
                leftEye.Count >= 20 && rightEye.Count >= 20,
                $"Confusion normal green eyes must be present except for brief closed frame: {cell}.");
            Require(leftHand.Count >= 120 && rightHand.Count >= 120,
                $"Confusion both hands lost: {cell}.");
            leftEyes.Add(leftEye.Y); rightEyes.Add(rightEye.Y);
            leftHands.Add(leftHand.Y); rightHands.Add(rightHand.Y);
            headPositions.Add(headRegion.X);
            prior = actual;
            Console.WriteLine($"INFORMATION confusion {cell}: head={headRegion.X:F1}/{headRegion.Y:F1}; " +
                $"foot={feetRegion.X:F1}/{feetRegion.Bottom}; eyes={leftEye.Count}/{rightEye.Count} " +
                $"at {leftEye.Y:F1}/{rightEye.Y:F1}; hands={leftHand.Y:F1}/{rightHand.Y:F1}");
        }
        Require(leftEyes[2] - leftEyes[1] >= 7 && rightEyes[2] - rightEyes[1] >= 7 &&
            leftEyes[2] - leftEyes[3] >= 7 && rightEyes[2] - rightEyes[3] >= 7,
            "Confusion eyes must look up, down, up using distinct normal-irised drawings.");
        Require(leftHands[0]-leftHands[1] >= 15 && rightHands[0]-rightHands[1] >= 15 &&
            leftHands[4]-leftHands[3] >= 12 && rightHands[4]-rightHands[3] >= 12,
            "Confusion both hands must lift toward chest then relax before returning.");
        Require(headPositions.Max()-headPositions.Min() >= 2 && AlphaOverlap(prior,baseline) >= .90,
            "Confusion restrained sway and final transition to exact neutral must both remain.");
    }

    // Independent landmark envelopes for the six authored bow drawings. The
    // face-center test is distinct from the moving curls' outer silhouette.
    // Allow the intended forward bow and natural hair spread; only stable
    // character geometry and the standing support region are constrained.
    private static (int Top, int Width, double FaceX) StartupBowLandmarks(byte[] p)
    {
        int top = 368, left = 288, right = -1, count = 0;
        long sumX = 0;
        for (int y = 0; y < 220; ++y)
        for (int x = 0; x < 288; ++x)
        {
            int i = (y * 288 + x) * 4;
            int b = p[i], g = p[i+1], r = p[i+2], a = p[i+3];
            if (a < 128) continue;
            if (y < 216 && r > 1.20*g && g > 1.06*b && r > 1.35*b)
            { top = Math.Min(top,y); left = Math.Min(left,x); right = Math.Max(right,x); }
            if (y >= 115 && x > 90 && x < 204 && r > 195 && g > 165 && b > 130 &&
                r-g < 75 && g-b < 55 && r > g) { sumX += x; ++count; }
        }
        return (top, right-left+1, count == 0 ? double.NaN : (double)sumX/count);
    }

    private static bool StartupBowGeometryMatches(byte[][] cells, byte[] neutral)
    {
        // Not derived from product registry: independently reviewed drawn phases.
        int[] tops = [13,23,37,43,22,13];
        if (cells.Length != tops.Length || cells.Any(p => p.Length != 288*368*4)) return false;
        var anchor = StartupBowLandmarks(neutral);
        for (int i = 0; i < cells.Length; ++i)
        {
            var p = cells[i]; var q = StartupBowLandmarks(p);
            if (Math.Abs(q.Top-tops[i]) > 2 || q.Width is < 228 or > 240 ||
                !double.IsFinite(q.FaceX) || Math.Abs(q.FaceX-anchor.FaceX) > 4 ||
                !p.AsSpan(222*288*4).SequenceEqual(neutral.AsSpan(222*288*4))) return false;
        }
        return true;
    }

    private static void CheckStartupBowContinuity()
    {
        static byte[] Pixels(BitmapSource frame)
        {
            byte[] p = new byte[288*368*4];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(p, 288*4, 0);
            return p;
        }
        var original = BundledReactionDrawing.LoadBitmap("Mascot.png");
        var artwork = new BundledReactionDrawing(original);
        var expectedCount = 6; // Separate expected atlas cardinality.
        var source = BundledReactionDrawing.LoadBitmap("LocalActions/startup-bow.png");
        Require(source.PixelWidth == 288*expectedCount && source.PixelHeight == 368,
            "Startup bow must provide all six independent authored drawings.");
        var frames = Enumerable.Range(0,expectedCount).Select(i => Pixels(new CroppedBitmap(source,
            new Int32Rect(i*288,0,288,368)))).ToArray();
        var atlas = BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var baseline = Pixels(new CroppedBitmap(atlas, new Int32Rect(0,0,288,368)));
        Require(StartupBowGeometryMatches(frames,baseline), "Startup bow geometry or stable garment anchor changed.");
        // Pixel-level negative controls: an absent phase, shuffled middle frames,
        // a displaced whole head, and a moved foot must be detected.
        Require(!StartupBowGeometryMatches(frames[..3],baseline), "Missing bow cells passed geometry guard.");
        var reversed = frames.ToArray(); (reversed[1],reversed[2])=(reversed[2],reversed[1]);
        Require(!StartupBowGeometryMatches(reversed,baseline), "Reordered bow middle cells passed guard.");
        var shifted = frames.Select(p => (byte[])p.Clone()).ToArray();
        for (int y=0;y<216;++y)
        {
            Array.Clear(shifted[3],y*288*4,288*4);
            Array.Copy(frames[3],y*288*4,shifted[3],(y*288+10)*4,(288-10)*4);
        }
        Require(!StartupBowGeometryMatches(shifted,baseline), "Displaced head passed guard.");
        var slipped = frames.Select(p => (byte[])p.Clone()).ToArray();
        slipped[3][(350*288+140)*4] ^= 1;
        Require(!StartupBowGeometryMatches(slipped,baseline), "Changed support pixels passed guard.");
        var preview = CharacterReactionState.PreviewMotions["startup-bow"];
        int[] times = [0,60,125,200,800,865,950]; int[] sequence = [0,1,2,3,2,4,5];
        for (int i = 0; i < times.Length; ++i)
        {
            var cell = preview.Timeline.Cell(preview.TimelineTime(times[i]));
            Require(cell == sequence[i], $"Bow preview has wrong actual phase {i}.");
            var picture = artwork.Frame(preview.Artwork,0,0,0,cell);
            var registered = (BitmapSource)BlinkSourceDrawing(picture).ImageSource;
            Require(Pixels(registered).AsSpan().SequenceEqual(frames[cell]),$"Wrong bow artwork at phase {i}.");
        }
        foreach (double dpi in new double[] {1,1.25})
        {
            artwork.SetDisplayScale(Math.Min(1,260*dpi/original.PixelHeight));
            var rest = RenderMascotPixels(artwork.RestingImage,original,260,dpi);
            var rendered = sequence.Select(i => RenderMascotPixels(artwork.LocalFrame("startup-bow",i),original,260,dpi)).ToArray();
            Require(!rest.AsSpan().SequenceEqual(rendered[0]) && !rest.AsSpan().SequenceEqual(rendered[^1]),
                "Bow entry/recovery disappeared at standard displayed size.");
            for (int i=1;i<rendered.Length;++i)
                Require(!rendered[i-1].AsSpan().SequenceEqual(rendered[i]), "Bow adjacent displayed phases are identical.");
        }
        Console.WriteLine("PASS startup bow six drawings, pose landmarks, product sequence and negative controls");
    }

    private static byte[] WavePixels(BitmapSource frame)
    {
        byte[] p=new byte[288*368*4];
        new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0).CopyPixels(p,288*4,0);
        return p;
    }
    private static bool WaveFixedBodyMatches(byte[] basis,byte[] frame)
    {
        if (!basis.AsSpan(0,150*288*4).SequenceEqual(frame.AsSpan(0,150*288*4)) ||
            !basis.AsSpan(326*288*4).SequenceEqual(frame.AsSpan(326*288*4))) return false;
        for(int y=222;y<326;++y)
            if(!basis.AsSpan((y*288+125)*4,(288-125)*4).SequenceEqual(frame.AsSpan((y*288+125)*4,(288-125)*4))) return false;
        return true;
    }
    private static int WaveRegionChanges(byte[] first,byte[] second,Int32Rect area)
    {
        int count=0;
        for(int y=area.Y;y<area.Y+area.Height;++y)
        for(int x=area.X;x<area.X+area.Width;++x)
        { int index=(y*288+x)*4;if(!first.AsSpan(index,4).SequenceEqual(second.AsSpan(index,4)))++count; }
        return count;
    }
    // Independent hand boxes observed from the actual pose source, not derived
    // from the production mask/order. Largest connected skin island isolates
    // the actual hand from hair highlights or the gold embroidery.
    private static readonly Int32Rect[] WaveHands =
        [new(70,232,42,40),new(65,174,47,44),new(63,150,49,54),new(72,153,46,53),
         new(65,179,47,46),new(65,235,45,38),new(60,200,52,44),new(60,246,40,40)];
    private static (double X,double Y,int Area) WaveHand(byte[] p,Int32Rect area)
    {
        var visited=new bool[area.Width,area.Height];int best=0;long bestX=0,bestY=0;
        bool Skin(int x,int y)
        { int i=(y*288+x)*4;int b=p[i],g=p[i+1],r=p[i+2];return r>215&&g>165&&b>132&&r-g<75&&g-b<64&&p[i+3]>150; }
        for(int sy=0;sy<area.Height;++sy)
        for(int sx=0;sx<area.Width;++sx)
        {
            if(visited[sx,sy])continue;visited[sx,sy]=true;
            if(!Skin(sx+area.X,sy+area.Y))continue;
            var queue=new Queue<(int X,int Y)>();queue.Enqueue((sx,sy));int n=0;long xx=0,yy=0;
            while(queue.Count>0)
            {
                var (x,y)=queue.Dequeue();++n;xx+=x+area.X;yy+=y+area.Y;
                foreach(var (a,b) in new[] {(x-1,y),(x+1,y),(x,y-1),(x,y+1)})
                {
                    if(a<0||b<0||a>=area.Width||b>=area.Height||visited[a,b])continue;
                    visited[a,b]=true;if(Skin(a+area.X,b+area.Y))queue.Enqueue((a,b));
                }
            }
            if(n>best){best=n;bestX=xx;bestY=yy;}
        }
        return best==0?(double.NaN,double.NaN,0):((double)bestX/best,(double)bestY/best,best);
    }
    private static bool WaveGeometryMatches(byte[][] frames,byte[] basis)
    {
        double[] x=[89.3,88.9,87.7,97.9,87.8,85.2,85.7,77.4];
        double[] y=[252.4,203.8,184.1,187.0,209.1,252.7,219.5,268.0];
        if(frames.Length!=8||frames.Any(f=>f.Length!=basis.Length))return false;
        for(int i=0;i<frames.Length;++i)
        {
            var p=frames[i];var hand=WaveHand(p,WaveHands[i]);
            if(!WaveFixedBodyMatches(basis,p)||hand.Area<150||!double.IsFinite(hand.X)||
                Math.Abs(hand.X-x[i])>4||Math.Abs(hand.Y-y[i])>5)return false;
            if(i<7&&(WaveRegionChanges(basis,p,new Int32Rect(40,196,85,39))<500||
                WaveRegionChanges(basis,p,new Int32Rect(40,230,75,80))<500))return false;
        }
        var outward=WaveHand(frames[2],WaveHands[2]);var inward=WaveHand(frames[3],WaveHands[3]);
        return inward.X-outward.X>=7 && Math.Abs(inward.Y-outward.Y)<=6 &&
            WaveRegionChanges(frames[2],frames[3],new Int32Rect(40,196,85,39))>30 &&
            WaveRegionChanges(frames[2],frames[3],new Int32Rect(40,230,75,80))>30 &&
            frames[7].AsSpan().SequenceEqual(basis);
    }
    private static void CheckWavePackCompatibility(BitmapSource original)
    {
        var folder=Directory.CreateTempSubdirectory("wave-pack-");
        try
        {
            var pack=Path.Combine(folder.FullName,"reactions","default");Directory.CreateDirectory(pack);
            var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
            using(var outFile=File.Create(Path.Combine(pack,"atlas.png")))
            {var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(atlas));encoder.Save(outFile);}
            File.WriteAllText(Path.Combine(pack,"pack.json"),"""
                {"version":1,"baseArtwork":"bundled","canvasWidth":288,"canvasHeight":368,"anchorX":144,"anchorY":360,
                 "actions":{"idle":{"frames":[{"file":"atlas.png","x":0,"y":0,"durationMs":100}]},
                 "waving":{"frames":[{"file":"atlas.png","x":0,"y":736,"durationMs":100},
                 {"file":"atlas.png","x":576,"y":736,"durationMs":300},
                 {"file":"atlas.png","x":576,"y":0,"durationMs":200}]}}}
                """);
            var artwork=new CharacterReactionArtwork(original,folder.FullName,bundledArtwork:true);
            Require(artwork.UsesCustomPack,"legacy waving pack must load");
            foreach(var (progress,expected) in new[] {(0d,new Int32Rect(0,736,288,368)),(.2,new Int32Rect(576,736,288,368)),(.8,new Int32Rect(576,0,288,368))})
            {
                var image=artwork.Frame("waving",progress,0,0,-1);
                Require((BlinkSourceDrawing(image).ImageSource as CroppedBitmap)?.SourceRect==expected,
                    "legacy waving key must select its original progress-based pack frames");
            }
        }
        finally{folder.Delete(true);}
    }

    private static byte[] LookPixels(BitmapSource frame)
    {
        byte[] p = new byte[288*368*4];
        new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0).CopyPixels(p,288*4,0);
        // Transparent hidden RGB is not displayed.
        for(int i=0;i<p.Length;i+=4)if(p[i+3]==0)Array.Clear(p,i,3);
        return p;
    }

    private static bool LookGeometryMatches(byte[][] frames,byte[] baseline)
    {
        double[] eyeX=[146.1,140,130.8,127,151.3,154.1,156.6,144.6,144,147.3,146.7,144.8,142.8];
        double[] eyeY=[144.7,144.7,145.4,144.7,144.7,144,143.7,141.3,140.3,134.9,147.4,151.8,164.2];
        if(frames.Length!=13||frames.Any(p=>p.Length!=288*368*4))return false;
        for(int k=0;k<frames.Length;k++)
        {
            var p=frames[k];int left=288,right=-1,top=368,count=0,otherChanges=0;long sx=0,sy=0;
            for(int y=0;y<368;y++)for(int x=0;x<288;x++)
            {
                int o=(y*288+x)*4;int b=p[o],g=p[o+1],r=p[o+2],al=p[o+3];
                if(al>=128&&y<180){left=Math.Min(left,x);right=Math.Max(right,x);top=Math.Min(top,y);}
                if(al>=200&&g>r*1.04&&g>b*1.2&&g>58&&r>40&&y>90&&y<205&&x>40&&x<240){count++;sx+=x;sy+=y;}
                if(k is 1 or 4 or 7 or 10 && !p.AsSpan(o,4).SequenceEqual(baseline.AsSpan(o,4)) &&
                    !(x>=105&&x<=186&&y>=134&&y<=159))otherChanges++;
            }
            if(top<8||top>12||right-left+1<229||right-left+1>238||
                count<80||Math.Abs((double)sx/count-eyeX[k])>2||Math.Abs((double)sy/count-eyeY[k])>2||
                otherChanges!=0||!p.AsSpan(222*288*4).SequenceEqual(baseline.AsSpan(222*288*4)))return false;
        }
        return frames[0].AsSpan().SequenceEqual(baseline);
    }

    private static void CheckLookCustomPack(BitmapSource original,BitmapSource normal)
    {
        var folder=Directory.CreateTempSubdirectory("look-pack-");
        try
        {
            var pack=Path.Combine(folder.FullName,"reactions","default");Directory.CreateDirectory(pack);
            var tile=LookPixels(normal);
            var sheet=new WriteableBitmap(16*288,368,96,96,PixelFormats.Bgra32,null);
            for(int i=0;i<16;i++)
                sheet.WritePixels(new Int32Rect(i*288,0,288,368),tile,288*4,0);
            using(var f=File.Create(Path.Combine(pack,"sheet.png")))
            {var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(sheet));encoder.Save(f);}
            var idle=new[]{new {file="sheet.png",x=0,y=0,durationMs=100}};
            var directions=Enumerable.Range(0,16).Select(i=>new {file="sheet.png",x=i*288,y=0,durationMs=100}).ToArray();
            var reviewFrames=new[]{new {file="sheet.png",x=2*288,y=0,durationMs=100},
                new {file="sheet.png",x=8*288,y=0,durationMs=300},new {file="sheet.png",x=14*288,y=0,durationMs=200}};
            File.WriteAllText(Path.Combine(pack,"pack.json"),System.Text.Json.JsonSerializer.Serialize(
                new {version=1,baseArtwork="bundled",canvasWidth=288,canvasHeight=368,anchorX=144,anchorY=360,
                    actions=new {idle=new {frames=idle},look=new {frames=directions},review=new {frames=reviewFrames}}}));
            var artwork=new CharacterReactionArtwork(original,folder.FullName,bundledArtwork:true);
            Require(artwork.UsesCustomPack,"legacy 16-direction pack loads");
            for(int i=0;i<16;i++)
            {
                double a=i*Math.PI/8;
                foreach(string key in new[]{"look","waiting"})
                {
                    var image=artwork.Frame(key,1,Math.Cos(a),Math.Sin(a),-1);
                    Require((BlinkSourceDrawing(image).ImageSource as CroppedBitmap)?.SourceRect==new Int32Rect(i*288,0,288,368),
                        $"legacy {key} uses original direction {i}");
                }
            }
            var rest=artwork.Frame("look",0,0,0,-1);
            Require((BlinkSourceDrawing(rest).ImageSource as CroppedBitmap)?.SourceRect==new Int32Rect(0,0,288,368),"legacy neutral fallback");
            foreach(var (progress,index) in new[]{(0d,2),(.2,8),(.8,14)})
            {
                var image=artwork.Frame("review",progress,0,0,-1);
                Require((BlinkSourceDrawing(image).ImageSource as CroppedBitmap)?.SourceRect==new Int32Rect(index*288,0,288,368),
                    "legacy review uses original clip progress");
            }
        }
        finally{folder.Delete(true);}
    }
    private static void CheckWaveContinuity()
    {
        var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var basis=WavePixels(new CroppedBitmap(atlas,new Int32Rect(0,0,288,368)));
        var old=WavePixels(new CroppedBitmap(atlas,new Int32Rect(0,736,288,368)));
        var source=BundledReactionDrawing.LoadBitmap("LocalActions/waving.png");
        Require(source.PixelWidth==8*288&&source.PixelHeight==368,"eight standard wave cells, including original final rest");
        var frames=Enumerable.Range(0,8).Select(i=>WavePixels(new CroppedBitmap(source,new Int32Rect(i*288,0,288,368)))).ToArray();
        Require(WaveGeometryMatches(frames,basis),"wave actual arm path, lateral hand turn and fixed support geometry changed");
        Require(!WaveGeometryMatches(frames[..3],basis),"missing wave cells passed guard");
        var direct=Enumerable.Repeat(old,8).ToArray();direct[7]=basis;
        Require(!WaveGeometryMatches(direct,basis),"old direct whole-body wave passed guard");
        var bounce=frames.Select(f=>(byte[])f.Clone()).ToArray();Array.Clear(bounce[2]);
        Array.Copy(frames[2],288*4,bounce[2],0,288*367*4);
        Require(!WaveGeometryMatches(bounce,basis),"whole body vertical bounce passed support guard");
        var noTurn=frames.ToArray();noTurn[3]=noTurn[2];Require(!WaveGeometryMatches(noTurn,basis),"missing lateral wrist turn passed guard");
        var reordered=frames.ToArray();(reordered[0],reordered[1])=(reordered[1],reordered[0]);
        Require(!WaveGeometryMatches(reordered,basis),"reordered lift cells passed guard");
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing=new BundledReactionDrawing(original);var preview=CharacterReactionState.PreviewMotions["wave"];
        int[] order=[0,6,1,2,3,2,4,6,5,7];
        foreach (var dpi in new double[] {1,1.25})
        {
            drawing.SetDisplayScale(Math.Min(1,260*dpi/original.PixelHeight));
            var rest=RenderMascotPixels(drawing.RestingImage,original,260,dpi);
            byte[]? previous=null;
            for(int i=0;i<order.Length;++i)
            {
                int cell=preview.Timeline.Cell(preview.TimelineTime(i*60));
                Require(cell==order[i],"wave preview uses independent authored phase order");
                var frame=drawing.Frame(preview.Artwork,0,0,0,cell);
                var photo=(BitmapSource)BlinkSourceDrawing(frame).ImageSource;
                Require(WavePixels(photo).AsSpan().SequenceEqual(frames[cell]),"actual wave phase must use exact authored cell");
                var pixels=RenderMascotPixels(frame,original,260,dpi);
                if(previous is not null)Require(!previous.AsSpan().SequenceEqual(pixels),"adjacent wave frames cannot be identical at standard size");
                if(i==order.Length-1)Require(rest.AsSpan().SequenceEqual(pixels),"wave settles to the exact original image");
                previous=pixels;
            }
        }
        CheckWavePackCompatibility(original);
        Console.WriteLine("PASS wave authored lift, lateral wrist, stable support, actual preview and legacy custom pack");
    }

    private static void CheckJumpPackCompatibility(BitmapSource original)
    {
        var folder=Directory.CreateTempSubdirectory("jump-pack-");
        try
        {
            var pack=Path.Combine(folder.FullName,"reactions","default");Directory.CreateDirectory(pack);
            var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
            using(var outFile=File.Create(Path.Combine(pack,"atlas.png")))
            {var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(atlas));encoder.Save(outFile);}
            File.WriteAllText(Path.Combine(pack,"pack.json"),"""
                {"version":1,"baseArtwork":"bundled","canvasWidth":288,"canvasHeight":368,"anchorX":144,"anchorY":360,
                 "actions":{"idle":{"frames":[{"file":"atlas.png","x":0,"y":0,"durationMs":100}]},
                 "jumping":{"frames":[{"file":"atlas.png","x":288,"y":736,"durationMs":100},
                 {"file":"atlas.png","x":576,"y":736,"durationMs":300},
                 {"file":"atlas.png","x":576,"y":0,"durationMs":200}]}}}
                """);
            var artwork=new CharacterReactionArtwork(original,folder.FullName,bundledArtwork:true);
            Require(artwork.UsesCustomPack,"legacy jumping pack must load");
            foreach(var (progress,expected) in new[] {(0d,new Int32Rect(288,736,288,368)),(.2,new Int32Rect(576,736,288,368)),(.8,new Int32Rect(576,0,288,368))})
            {
                var image=artwork.Frame("jumping",progress,0,0,-1);
                Require((BlinkSourceDrawing(image).ImageSource as CroppedBitmap)?.SourceRect==expected,
                    "legacy jumping key must select its original progress-based pack frames");
            }
        }
        finally{folder.Delete(true);}
    }
    private static byte[] JumpPixels(BitmapSource source)
    {
        var p=new byte[source.PixelWidth*source.PixelHeight*4];
        new FormatConvertedBitmap(source,PixelFormats.Pbgra32,null,0).CopyPixels(p,source.PixelWidth*4,0);
        return p;
    }

    private static (int Top,int Bottom) JumpAlphaBounds(byte[] p,int width)
    {
        int top=int.MaxValue,bottom=-1;
        for(int i=3;i<p.Length;i+=4)
            if(p[i]>=128){int y=i/4/width;top=Math.Min(top,y);bottom=Math.Max(bottom,y);}
        return(top,bottom);
    }

    private static bool JumpGeometryMatches(byte[][] frames,byte[] basis)
    {
        // Independent coordinates measured against the original normal drawing.
        int[] headShift=[4,9,-6,-15,-30,-23,-6,0];
        int[] soles=[399,399,399,384,373,387,399,399];
        const int stride=288*4;
        if(frames.Length!=8||frames.Any(p=>p.Length!=408*stride)||basis.Length!=368*stride)return false;
        for(int i=0;i<8;i++)
        {
            var p=frames[i];var bounds=JumpAlphaBounds(p,288);
            if(bounds.Top!=51+headShift[i]||bounds.Bottom!=soles[i])return false;
            // Face, ornament and head scale are exact after intended rigid
            // vertical motion (the expression below y150 may change).
            if(!p.AsSpan((40+headShift[i])*stride,150*stride).SequenceEqual(basis.AsSpan(0,150*stride)))return false;
            if(soles[i]==399&&!p.AsSpan(379*stride).SequenceEqual(basis.AsSpan(339*stride)))return false;
            if(i==7)continue;
            var changed=0;
            for(int y=225;y<325;y++)
            for(int x=30;x<258;x++)
                if(!p.AsSpan(((40+headShift[i]+y)*288+x)*4,4).SequenceEqual(basis.AsSpan((y*288+x)*4,4)))changed++;
            if(changed<1000)return false; // a rigid whole-body bounce is not a drawing of joint/cloth movement
        }
        return frames[7].AsSpan(40*stride).SequenceEqual(basis) &&
            JumpAlphaBounds(frames[7],288)==(51,399);
    }

    private static void CheckJumpContinuity()
    {
        var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var basis=JumpPixels(new CroppedBitmap(atlas,new Int32Rect(0,0,288,368)));
        var source=BundledReactionDrawing.LoadBitmap("LocalActions/jumping.png");
        Require(source.PixelWidth==2304&&source.PixelHeight==408,"eight standard jump cells with transparent headroom");
        var frames=Enumerable.Range(0,8).Select(i=>JumpPixels(new CroppedBitmap(source,new Int32Rect(i*288,0,288,408)))).ToArray();
        Require(JumpGeometryMatches(frames,basis),"jump head, support, lift and body articulation");
        Require(!JumpGeometryMatches(frames[..4],basis),"missing cells passed");
        var direct=Enumerable.Repeat(new byte[288*408*4],8).ToArray();
        var old=JumpPixels(new CroppedBitmap(atlas,new Int32Rect(288,736,288,368)));
        for(int i=0;i<7;i++){direct[i]=new byte[288*408*4];Array.Copy(old,0,direct[i],40*288*4,old.Length);}
        direct[7]=frames[7];
        Require(!JumpGeometryMatches(direct,basis),"old whole-body direct jump passed");
        var reordered=frames.ToArray();(reordered[3],reordered[5])=(reordered[5],reordered[3]);
        Require(!JumpGeometryMatches(reordered,basis),"reversed air stages passed");
        var slipped=frames.Select(x=>(byte[])x.Clone()).ToArray();slipped[1][(392*288+140)*4]^=1;
        Require(!JumpGeometryMatches(slipped,basis),"planted foot shift passed");
        var rigid=frames.ToArray();rigid[4]=new byte[288*408*4];Array.Copy(basis,0,rigid[4],10*288*4,basis.Length);
        Require(!JumpGeometryMatches(rigid,basis),"rigid whole-body bounce passed");
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing=new BundledReactionDrawing(original);var preview=CharacterReactionState.PreviewMotions["jump"];
        int[] order=[0,1,2,3,4,5,6,1,0,7],times=[0,60,125,185,245,325,385,445,510,570];
        foreach(double dpi in new double[]{1,1.25,1.5,2})
        {
            double width=Math.Floor(260*dpi*original.PixelWidth/original.PixelHeight);
            drawing.SetDisplayScale(Math.Min(width/original.PixelWidth,260*dpi/original.PixelHeight));
            var rest=RenderMascotPixels(drawing.RestingImage,original,260,dpi);
            int renderedWidth=(int)width;
            var restBounds=JumpAlphaBounds(rest,renderedWidth);
            byte[]? previous=null;
            for(int i=0;i<order.Length;i++)
            {
                int cell=preview.Timeline.Cell(preview.TimelineTime(times[i]));
                Require(cell==order[i],"actual jump preview phase");
                var image=drawing.Frame(preview.Artwork,0,0,0,cell);
                Require(JumpPixels((BitmapSource)BlinkSourceDrawing(image).ImageSource).AsSpan().SequenceEqual(frames[cell]),"exact product jump cell");
                var rendered=RenderMascotPixels(image,original,260,dpi);
                var bounds=JumpAlphaBounds(rendered,renderedWidth);
                Require(bounds.Top>0,"no head clipping at standard DPI");
                if(cell is 0 or 1 or 2 or 6 or 7) Require(Math.Abs(bounds.Bottom-restBounds.Bottom)<=1,"planted sole position");
                if(cell==4) Require((restBounds.Bottom-bounds.Bottom)/dpi is >12 and <19,"intentional apex rise");
                if(previous is not null)Require(!previous.AsSpan().SequenceEqual(rendered),"distinct adjacent jump stages");
                if(cell==7)Require(rest.AsSpan().SequenceEqual(rendered),"exact recovery of normal display");
                previous=rendered;
            }
        }
        CheckJumpPackCompatibility(original);
        Console.WriteLine("PASS jump authored articulation, planted support, airborne rise, no clipping, actual preview and legacy clip");
    }


    private static void CheckLookContinuity()
    {
        var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var neutral=new CroppedBitmap(atlas,new Int32Rect(0,0,288,368));var baseline=LookPixels(neutral);
        var source=BundledReactionDrawing.LoadBitmap("LocalActions/look-continuity.png");
        Require(source.PixelWidth==13*288&&source.PixelHeight==368,"look art has 13 cells");
        var frames=Enumerable.Range(0,13).Select(i=>LookPixels(new CroppedBitmap(source,new Int32Rect(i*288,0,288,368)))).ToArray();
        Require(LookGeometryMatches(frames,baseline),"directional art preserves original feet, eye lead and gradual face direction");
        Require(!LookGeometryMatches(frames[..7],baseline),"missing look cells passed");
        var wrong=frames.ToArray();(wrong[3],wrong[6])=(wrong[6],wrong[3]);
        Require(!LookGeometryMatches(wrong,baseline),"reversed gaze direction passed");
        var direct=frames.ToArray();direct[1]=direct[2]=direct[3];
        Require(!LookGeometryMatches(direct,baseline),"old direct switch passed");
        var moved=frames.Select(p=>(byte[])p.Clone()).ToArray();moved[11][(350*288+140)*4]^=1;
        Require(!LookGeometryMatches(moved,baseline),"foot movement passed");
        var leaking=frames.Select(p=>(byte[])p.Clone()).ToArray();leaking[1][(85*288+140)*4]^=1;
        Require(!LookGeometryMatches(leaking,baseline),"eye lead changes hair passed");
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");
        var drawing=new BundledReactionDrawing(original);
        foreach(double dpi in new double[]{1,1.25,1.5,2})
        foreach(var (key,apex) in new[]{("look-left",3),("look-right",6),("look-up",9),("look-down",12)})
        {
            drawing.SetDisplayScale(Math.Min(1,260*dpi/original.PixelHeight));
            var rest=RenderMascotPixels(drawing.RestingImage,original,260,dpi);
            var preview=CharacterReactionState.PreviewMotions[key];
            int[] times=[0,60,120,180,420,480,540],order=[0,apex-2,apex-1,apex,apex-1,apex-2,0];
            byte[]? last=null;
            for(int i=0;i<order.Length;i++)
            {
                int cell=preview.Timeline.Cell(preview.TimelineTime(times[i]));
                Require(cell==order[i],$"actual look preview {key}/{i}");
                var image=drawing.Frame(preview.Artwork,0,0,0,cell);
                Require(LookPixels((BitmapSource)BlinkSourceDrawing(image).ImageSource).AsSpan().SequenceEqual(frames[cell]),"exact authored look frame");
                var pixels=RenderMascotPixels(image,original,260,dpi);
                if(cell==0)Require(rest.AsSpan().SequenceEqual(pixels),"look starts and returns exactly normal");
                if(last is not null)Require(!last.AsSpan().SequenceEqual(pixels),"adjacent look frames visible");
                last=pixels;
            }
        }
        CheckLookCustomPack(original,neutral);
        Console.WriteLine("PASS directional look authored lead, native fixed body, preview sequence and actual legacy 16-direction pack");
    }

    private static void CheckReviewContinuity()
    {
        var source=BundledReactionDrawing.LoadBitmap("LocalActions/look-continuity.png");
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");var drawing=new BundledReactionDrawing(original);
        var preview=CharacterReactionState.PreviewMotions["review"];
        int[] times=[0,60,120,180,620,665,710],order=[0,10,11,12,11,10,0];
        int[] handedOffTimes=[200,225,270,315,360,405,450,820,865,910];
        int[] handedOffCells=[3,2,1,0,10,11,12,11,10,0];
        foreach(double dpi in new double[]{1,1.25,1.5,2})
        {
            drawing.SetDisplayScale(Math.Min(1,260*dpi/original.PixelHeight));
            var rest=RenderMascotPixels(drawing.RestingImage,original,260,dpi);
            byte[]? prior=null;
            for(int i=0;i<times.Length;i++)
            {
                int cell=preview.Timeline.Cell(preview.TimelineTime(times[i]));
                Require(cell==order[i]&&preview.Artwork=="look-continuity","review uses downward look artwork");
                var image=drawing.Frame(preview.Artwork,0,0,0,cell);
                var selected=LookPixels((BitmapSource)BlinkSourceDrawing(image).ImageSource);
                var expected=LookPixels(new CroppedBitmap(source,new Int32Rect(288*cell,0,288,368)));
                Require(selected.AsSpan().SequenceEqual(expected),"review exact shared native drawing");
                var pixels=RenderMascotPixels(image,original,260,dpi);
                if(cell==0)Require(rest.AsSpan().SequenceEqual(pixels),"review enters/exits exactly normal");
                if(prior is not null)Require(!prior.AsSpan().SequenceEqual(pixels),"review in-between visible");
                prior=pixels;
            }
            var state=new CharacterReactionState();state.ObserveCursor((-1,0));state.Sample(0);state.Sample(60);state.Sample(120);
            var present=state.Sample(180);
            var left=RenderMascotPixels(drawing.Frame(present.Artwork,0,0,0,present.ArtworkCell),original,260,dpi);
            state.SendAccepted("review-transition",200);prior=null;
            for(int i=0;i<handedOffTimes.Length;i++)
            {
                var f=state.Sample(handedOffTimes[i]);
                Require(f.Pose==ReactionPose.Review&&f.ArtworkCell==handedOffCells[i]&&f.DurationMs==800,
                    "review takes currently shown left frame into authored down sequence");
                var pixels=RenderMascotPixels(drawing.Frame(f.Artwork,f.ArtworkProgress,f.GazeX,f.GazeY,f.ArtworkCell),original,260,dpi);
                if(i==0)Require(left.AsSpan().SequenceEqual(pixels),"handoff does not cut away from displayed left");
                if(prior is not null)Require(!prior.AsSpan().SequenceEqual(pixels),"review handed-off in-betweens visible");
                if(i==handedOffTimes.Length-1)Require(rest.AsSpan().SequenceEqual(pixels),"review handoff returns exactly normal");
                prior=pixels;
            }
        }
        Console.WriteLine("PASS review shared down art, actual inherited direction, finite preview and legacy clip fixture");
    }

    private static byte[] FailedPixels(BitmapSource frame)
    {
        var p=new byte[288*368*4];
        new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0).CopyPixels(p,288*4,0);
        for(int i=0;i<p.Length;i+=4)if(p[i+3]==0)Array.Clear(p,i,3);
        return p;
    }

    private static List<(double X,double Y,int Area)> FailedHands(byte[] p)
    {
        // Native skin threshold excludes the cold white shawl/gold patterns.
        // Count the connected hand components, not just color pixel totals.
        const int w=288,h=368;var skin=new bool[w*h];var seen=new bool[w*h];
        for(int y=240;y<306;y++)for(int x=44;x<245;x++)
        {
            int i=y*w+x,o=i*4;int b=p[o],g=p[o+1],r=p[o+2],a=p[o+3];
            skin[i]=r>188&&g>145&&b>112&&r-g<85&&g-b<65&&r-b>20&&r-g>4&&a>130;
        }
        var result=new List<(double X,double Y,int Area)>();
        for(int i=0;i<skin.Length;i++)
        {
            if(!skin[i]||seen[i])continue;
            var q=new Queue<int>();q.Enqueue(i);seen[i]=true;int n=0;long xx=0,yy=0;
            while(q.Count>0)
            {
                int j=q.Dequeue(),x=j%w,y=j/w;n++;xx+=x;yy+=y;
                foreach(var v in new[]{j-1,j+1,j-w,j+w})
                {
                    if(v<0||v>=skin.Length||seen[v]||!skin[v]||Math.Abs(v%w-x)+Math.Abs(v/w-y)!=1)continue;
                    seen[v]=true;q.Enqueue(v);
                }
            }
            if(n>=150)result.Add(((double)xx/n,(double)yy/n,n));
        }
        return result.OrderBy(x=>x.X).ToList();
    }

    private static int FailedRegionChanges(byte[] a,byte[] b,Int32Rect region)
    {
        int count=0;
        for(int y=region.Y;y<region.Y+region.Height;y++)
        for(int x=region.X;x<region.X+region.Width;x++)
        {
            int o=(y*288+x)*4;
            if(!a.AsSpan(o,4).SequenceEqual(b.AsSpan(o,4)))count++;
        }
        return count;
    }

    private static bool FailedGeometryMatches(byte[][] frames,byte[] basis)
    {
        double[] lx=[77.5,85.8,97.6,115.2,122,144.1,125.4,110.8,87.4,77.5];
        double[] rx=[209.4,198.2,189.4,169.9,161.9,144.1,163.6,177.2,198.7,209.4];
        double[] ly=[267.8,276.1,275.5,262.1,259.5,266.2,269.5,270.2,278.7,267.8];
        double[] ry=[267.4,277.7,276.9,263.6,260.1,266.2,269.7,271.3,280.6,267.4];
        if(frames.Length!=10||frames.Any(p=>p.Length!=288*368*4))return false;
        for(int i=0;i<frames.Length;i++)
        {
            var p=frames[i];var hands=FailedHands(p);
            if(!p.AsSpan(0,105*288*4).SequenceEqual(basis.AsSpan(0,105*288*4))||
                !p.AsSpan(326*288*4).SequenceEqual(basis.AsSpan(326*288*4)))return false;
            if(hands.Count!=(i==5?1:2)||Math.Abs(hands[0].X-lx[i])>3||Math.Abs(hands[0].Y-ly[i])>4||
                Math.Abs(hands[^1].X-rx[i])>3||Math.Abs(hands[^1].Y-ry[i])>4)return false;
            if(i==5&&hands[0].Area<300)return false;
            if(i is >0 and <9&&(FailedRegionChanges(basis,p,new Int32Rect(40,199,208,38))<600||
                FailedRegionChanges(basis,p,new Int32Rect(40,237,208,73))<1500))return false;
        }
        return frames[0].AsSpan(190*288*4).SequenceEqual(basis.AsSpan(190*288*4)) &&
          FailedRegionChanges(frames[0],basis,new Int32Rect(130,160,30,22))>20 &&
          frames[9].AsSpan().SequenceEqual(basis);
    }

    private static void CheckFailedPackCompatibility(BitmapSource original)
    {
        var folder=Directory.CreateTempSubdirectory("failed-pack-");
        try
        {
            var pack=Path.Combine(folder.FullName,"reactions","default");Directory.CreateDirectory(pack);
            var atlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
            using(var f=File.Create(Path.Combine(pack,"atlas.png")))
            {var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(atlas));encoder.Save(f);}
            File.WriteAllText(Path.Combine(pack,"pack.json"),"""
                {"version":1,"baseArtwork":"bundled","canvasWidth":288,"canvasHeight":368,"anchorX":144,"anchorY":360,
                 "actions":{"idle":{"frames":[{"file":"atlas.png","x":0,"y":0,"durationMs":100}]},
                 "failed":{"frames":[{"file":"atlas.png","x":576,"y":736,"durationMs":100},
                 {"file":"atlas.png","x":0,"y":736,"durationMs":300},
                 {"file":"atlas.png","x":576,"y":0,"durationMs":200}]}}}
                """);
            var artwork=new CharacterReactionArtwork(original,folder.FullName,bundledArtwork:true);
            Require(artwork.UsesCustomPack,"legacy failed pack must load");
            foreach(var (progress,expected) in new[]{(0d,new Int32Rect(576,736,288,368)),(.2,new Int32Rect(0,736,288,368)),(.8,new Int32Rect(576,0,288,368))})
                Require((BlinkSourceDrawing(artwork.Frame("failed",progress,0,0,-1)).ImageSource as CroppedBitmap)?.SourceRect==expected,
                  "legacy failed selects original clip progress");
        }
        finally{folder.Delete(true);}
    }

    private static void CheckFailedContinuity()
    {
        var oldAtlas=BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var basis=FailedPixels(new CroppedBitmap(oldAtlas,new Int32Rect(0,0,288,368)));
        var source=BundledReactionDrawing.LoadBitmap("LocalActions/failed.png");
        Require(source.PixelWidth==2880&&source.PixelHeight==368,"ten failed cells include actual contact and normal");
        var frames=Enumerable.Range(0,10).Select(i=>FailedPixels(new CroppedBitmap(source,new Int32Rect(i*288,0,288,368)))).ToArray();
        Require(FailedGeometryMatches(frames,basis),"concern leads, hands gather/contact/release, head and planted support unchanged");
        Require(!FailedGeometryMatches(frames[..5],basis),"missing poses passed");
        var old=FailedPixels(new CroppedBitmap(oldAtlas,new Int32Rect(576,736,288,368)));
        var direct=Enumerable.Repeat(old,10).ToArray();direct[^1]=basis;
        Require(!FailedGeometryMatches(direct,basis),"old full-body cut passed");
        var noContact=frames.ToArray();noContact[5]=frames[4];
        Require(!FailedGeometryMatches(noContact,basis),"disconnected clasp passed");
        var reordered=frames.ToArray();(reordered[2],reordered[4])=(reordered[4],reordered[2]);
        Require(!FailedGeometryMatches(reordered,basis),"reordered approach passed");
        var slip=frames.Select(p=>(byte[])p.Clone()).ToArray();slip[5][(350*288+140)*4]^=1;
        Require(!FailedGeometryMatches(slip,basis),"shifted support passed");
        var frozen=frames.Select(p=>(byte[])p.Clone()).ToArray();
        Array.Copy(basis,199*288*4,frozen[4],199*288*4,38*288*4);
        Require(!FailedGeometryMatches(frozen,basis),"frozen shoulder passed");
        var noLead=frames.ToArray();noLead[0]=basis;
        Require(!FailedGeometryMatches(noLead,basis),"lost leading concern passed");
        var original=BundledReactionDrawing.LoadBitmap("Mascot.png");var drawing=new BundledReactionDrawing(original);
        var preview=CharacterReactionState.PreviewMotions["failed"];
        int[] times=[0,60,120,180,250,320,550,615,680,740];
        foreach(double dpi in new double[]{1,1.25,1.5,2})
        {
            drawing.SetDisplayScale(Math.Min(1,260*dpi/original.PixelHeight));
            var rest=RenderMascotPixels(drawing.RestingImage,original,260,dpi);
            byte[]? last=null;
            for(int i=0;i<times.Length;i++)
            {
                int cell=preview.Timeline.Cell(preview.TimelineTime(times[i]));
                Require(cell==i,"exact independent failed preview phase");
                var image=drawing.Frame(preview.Artwork,0,0,0,cell);
                Require(FailedPixels((BitmapSource)BlinkSourceDrawing(image).ImageSource).AsSpan().SequenceEqual(frames[i]),"exact failed product source");
                var pixels=RenderMascotPixels(image,original,260,dpi);
                if(last is not null)Require(!last.AsSpan().SequenceEqual(pixels),"adjacent failed phases visible");
                if(i==9)Require(rest.AsSpan().SequenceEqual(pixels),"failed returns exactly normal");
                last=pixels;
            }
        }
        CheckFailedPackCompatibility(original);
        Console.WriteLine("PASS concerned expression lead, hand contact and release, fixed head/feet, exact preview and legacy pack");
    }

    private static void CheckPreviewPoseAnchors()
    {
        var atlas = BundledReactionDrawing.LoadBitmap("MascotReactions.png");
        var neutral = new FormatConvertedBitmap(new CroppedBitmap(atlas,
            new Int32Rect(0, 0, 288, 368)), PixelFormats.Pbgra32, null, 0);
        CheckStartupBowContinuity();
        CheckWaveContinuity();
        CheckJumpContinuity();
        CheckLookContinuity();
        CheckReviewContinuity();
        CheckFailedContinuity();
        var failures = new List<string>();
        var body = new Int32Rect(0, 220, 288, 148);
        var crown = new Int32Rect(0, 0, 288, 115);
        var neutralBody = PoseRegionPixels(neutral, body);
        var neutralCrown = PoseRegionPixels(neutral, crown);
        CheckBreezeCrownControls(neutralCrown);
        CheckConfusionPoseAnchors(neutral);
        // These eye, mouth and side-hair regions are independently placed
        // from the neutral pose and the fixed face-registration review.
        var leftEye = new Int32Rect(90, 125, 50, 38);
        var rightEye = new Int32Rect(150, 125, 54, 38);
        var mouth = new Int32Rect(134, 160, 26, 21);
        var leftTips = new Int32Rect(0, 125, 70, 95);
        var rightTips = new Int32Rect(213, 125, 75, 95);
        foreach (var key in new[] { LocalMotionCells.GlanceLeft, LocalMotionCells.GlanceRight, LocalMotionCells.Breeze })
        {
            var source = new FormatConvertedBitmap(BundledReactionDrawing.LoadBitmap($"LocalActions/{key}.png"),
                PixelFormats.Pbgra32, null, 0);
            Require(source.PixelWidth == 3 * 288 && source.PixelHeight == 368,
                $"Idle pose atlas dimensions changed: {key}");
            foreach (int cell in new[] { 0, 1, 2 })
            {
                var frame = new CroppedBitmap(source, new Int32Rect(cell * 288, 0, 288, 368));
                var actualBody = PoseRegionPixels(frame, body);
                if (!neutralBody.AsSpan().SequenceEqual(actualBody))
                {
                    var diff = BlinkPixelDifference(neutralBody, actualBody, body.Width, (_, _) => false, out _);
                    failures.Add($"{key} cell {cell}: fixed lower-body registration changed, region={body}; {diff}");
                }
                if (key != LocalMotionCells.Breeze) continue;
                var actualCrown = PoseRegionPixels(frame, crown);
                var comparison = BreezeCrownDifferences(neutralCrown, actualCrown);
                var left = PoseRegionDifferences(neutral, frame, leftEye);
                var right = PoseRegionDifferences(neutral, frame, rightEye);
                var oral = PoseRegionDifferences(neutral, frame, mouth);
                var hairLeft = PoseRegionDifferences(neutral, frame, leftTips);
                var hairRight = PoseRegionDifferences(neutral, frame, rightTips);
                // The first cell leads with both hair tips, not the face.
                // The other cells contain the approved expression/recovery.
                bool expressionMatches = cell == 0
                    ? comparison.Reaction == 0 && left == 0 && right == 0 && oral == 0
                    : comparison.Reaction > 0 && left > 0 && right > 0 && oral > 0;
                var detail = $"fixed={comparison.Fixed}, alpha={comparison.Alpha}, forehead={comparison.Reaction}, " +
                    $"leftEye={left}, rightEye={right}, mouth={oral}, leftTips={hairLeft}, rightTips={hairRight}";
                Console.WriteLine($"INFORMATION breeze cell {cell}: {detail}");
                if (comparison.Fixed != 0 || comparison.Alpha != 0 || !expressionMatches || hairLeft == 0 || hairRight == 0)
                {
                    var diff = BlinkPixelDifference(neutralCrown, actualCrown, crown.Width, InBreezeForeheadReaction, out _);
                    failures.Add($"{key} cell {cell}: crown, silhouette, reaction phase or two-sided hair movement changed; {detail}; {diff}");
                }
            }
        }
        Require(failures.Count == 0, string.Join(" | ", failures));
        Console.WriteLine("PASS idle pose fixed body, breeze crown and silhouette, expressive reaction and two-sided hair lead");
    }

    private static byte[] RenderMascotPixels(ImageSource source, BitmapSource original, double height, double dpiScale,
        bool lowerBodyOnly = false, bool footOnly = false)
    {
        // Match the leading mascot Image in MainWindow; no production App startup or user data.
        var width = Math.Floor(original.PixelWidth * height * dpiScale / original.PixelHeight) / dpiScale;
        var image = new Image { Source = source, Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly, UseLayoutRounding = true };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        image.Measure(new Size(width, height));
        image.Arrange(new Rect(0, 0, width, height));
        image.UpdateLayout();
        var pixelWidth = (int)Math.Ceiling(width * dpiScale);
        var pixelHeight = (int)Math.Ceiling(height * dpiScale);
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96 * dpiScale, 96 * dpiScale, PixelFormats.Pbgra32);
        bitmap.Render(image);
        // Bottom 8% stays entirely inside native rows >=326 for our local
        // frame placement, even with the different DPI rounding cases.
        var lowerStart = footOnly ? (int)Math.Ceiling(pixelHeight * .92) : lowerBodyOnly ? pixelHeight * 3 / 4 : 0;
        var pixels = new byte[pixelWidth * (pixelHeight - lowerStart) * 4];
        bitmap.CopyPixels(new Int32Rect(0, lowerStart, pixelWidth, pixelHeight - lowerStart), pixels, pixelWidth * 4, 0);
        return pixels;
    }

    private static void RequirePhysicalScrollOwner(TextBoxBase body, string surface)
    {
        var presenter = FindPresenter(body);
        Require(presenter is { CanContentScroll: false, ScrollOwner: not null } &&
            presenter.ViewportHeight == body.ViewportHeight && presenter.ExtentHeight == body.ExtentHeight,
            $"{surface}: the native presenter does not own the scroll range.");
    }

    private static void CheckDraftEnd(TextBox editor)
    {
        var presenter = FindPresenter(editor)!;
        var view = presenter.TransformToAncestor(editor).TransformBounds(new Rect(new Point(), presenter.RenderSize));
        var end = editor.GetRectFromCharacterIndex(editor.Text.Length, trailingEdge: true);
        var pixel = 1 / VisualTreeHelper.GetDpi(editor).DpiScaleY;
        Require(editor.CaretIndex == editor.Text.Length && editor.ExtentHeight > editor.ViewportHeight &&
            editor.VerticalOffset > 0 && !end.IsEmpty && end.Top >= view.Top - pixel &&
            end.Bottom <= view.Bottom + pixel,
            $"The final draft caret is not visible: caret={end}, viewport={view}, offset={editor.VerticalOffset}.");
    }

    private static void CheckComposerClipboardPaste()
    {
        Phase("Composer paste text and attachment routing");
        var editor = new TextBox { Text = "既存テキスト" };
        IDataObject current = new DataObject(DataFormats.UnicodeText, @"C:\Fixtures\image.jpg");
        var attached = new List<ComposerPasteKind>();
        int unavailable = 0;
        ComposerClipboardPaste.Bind(editor, (_, kind) => attached.Add(kind), () => unavailable++, () => current);
        Require(ComposerClipboardPaste.Kind(current) == ComposerPasteKind.NativeText,
            "A file path copied as plain text must remain plain text.");

        var pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
        var bitmap = new DataObject(DataFormats.Bitmap, pixel);
        var mixed = new DataObject(DataFormats.UnicodeText, "説明文");
        mixed.SetData(DataFormats.Bitmap, pixel);
        Require(ComposerClipboardPaste.Kind(mixed) == ComposerPasteKind.NativeText,
            "Mixed rich content must keep the ordinary text path.");
        var html = new DataObject(DataFormats.Html, "<p>説明文<img></p>");
        html.SetData(DataFormats.Bitmap, pixel);
        Require(ComposerClipboardPaste.Kind(html) == ComposerPasteKind.NativeText,
            "Rich text must never be pasted as an attachment.");
        var realFiles = new DataObject(DataFormats.FileDrop, new[] { @"C:\Fixtures\note.txt", @"C:\Fixtures\image.jpg" });
        realFiles.SetData(DataFormats.UnicodeText, "説明文");
        realFiles.SetData(DataFormats.Bitmap, pixel);
        Require(ComposerClipboardPaste.Kind(realFiles) == ComposerPasteKind.Files,
            "Actual files must win over secondary text and bitmap formats.");

        foreach (var data in new IDataObject[] { realFiles, bitmap })
        {
            current = data;
            Require(ApplicationCommands.Paste.CanExecute(null, editor),
                "The built-in Paste command must be enabled for file and image data.");
            ApplicationCommands.Paste.Execute(null, editor);
        }
        Require(attached.SequenceEqual(new[] { ComposerPasteKind.Files, ComposerPasteKind.Image })
            && editor.Text == "既存テキスト" && unavailable == 0,
            "Routing Paste must call the attachment handler once without mutating the text.");
    }

    private static void Phase(string phase)
    {
        Console.WriteLine("TRACE conversation layout: " + phase);
        Console.Out.Flush();
    }

    private static void CheckTailInk(Window host, TextBox body, string finalLine, bool verifyNegativeControl,
        byte expectedPaperAlpha = 230)
    {
        Phase("terminal viewport geometry");
        var root = (FrameworkElement)host.Content;
        var client = CaptureClientRoot(root);
        var dpi = VisualTreeHelper.GetDpi(client);
        Phase($"terminal live coordinates: content={root.RenderSize}, HWND root={client.RenderSize}, content origin in HWND={root.TranslatePoint(new Point(), client)}");
        var terminal = body.Text.LastIndexOf(finalLine, StringComparison.Ordinal);
        Require(terminal > 0 && body.Text[(terminal + finalLine.Length)..].Trim('\r', '\n').Length == 0,
            "The synthetic marker is not the last nonblank line.");
        Require(body.ViewportHeight > 0 && Math.Abs(body.VerticalOffset -
            Math.Max(0, body.ExtentHeight - body.ViewportHeight)) <= 1 / dpi.DpiScaleY,
            "Production text did not reach the native terminal scroll offset.");

        var viewport = FindPresenter(body);
        Require(viewport is { ActualWidth: > 0, ActualHeight: > 0 }, "Production native scroll viewport not found.");
        var view = viewport!.TransformToAncestor(client).TransformBounds(
            new Rect(new Point(), viewport.RenderSize));
        var liveAnchor = Anchor(body, client, terminal);
        var end = Anchor(body, client, terminal + finalLine.Length - 1);
        Require(Math.Abs(liveAnchor.Y - end.Y) < 1 / dpi.DpiScaleY,
            "The marker wrapped; a one-line raster reference is not comparable.");
        Require(liveAnchor.Y >= view.Top - 1 / dpi.DpiScaleY && liveAnchor.Y < view.Bottom,
            "The native hit geometry cannot place the marker within its scroll viewport.");
        Phase($"terminal viewport settled: viewport={view}, anchor={liveAnchor}, dpi={dpi.PixelsPerInchY}");

        // Use the very same HistoryBodyBox factory and transparent HWND mode. The
        // isolated reference deliberately has no lower clip around the marker.
        // A chromatic foreground isolates the monochrome suffix from paper,
        // borders and header; color emoji is checked separately in native
        // selection, not claimed by this foreground-based raster.
        var factory = typeof(App).Assembly.GetType("HagoromoChan.Desktop.DesktopPanels", true)!;
        var reference = (TextBox)factory.GetMethod("HistoryBodyBox", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
        reference.Text = finalLine;
        reference.Width = reference.MaxWidth = body.ActualWidth;
        var tint = new SolidColorBrush(Color.FromRgb(255, 0, 255));
        var old = body.Foreground;
        // A no-ink subtraction in Pbgra32 is still background-dependent:
        // source-over changes both premultiplied color and alpha, and the
        // threshold is applied after byte quantization. Use the actual live
        // frame paper; a transparent reference is not an equivalent surface.
        if (body.Parent is not DockPanel { Parent: Border liveFrame } || liveFrame.Background is not SolidColorBrush livePaper)
            throw new LayoutCheckFailure("The live history body must be backed by its actual bubble paper.");
        Require(livePaper.Color.A == expectedPaperAlpha && livePaper.Opacity == 1,
            $"Terminal capture paper setting differs: expected alpha={expectedPaperAlpha}, actual={livePaper.Color.A}, opacity={livePaper.Opacity}.");
        // The actual card can extend beyond its ancestor's visible history
        // area. Verify paper on the registered terminal text pixels below,
        // not at an unrelated (and possibly clipped) frame midpoint.
        // The reference has the same color but an independent immutable
        // resource. Sharing a mutable brush between successive live HWNDs
        // lets their composition-channel lifetime affect the reference.
        var referenceBrush = new SolidColorBrush(livePaper.Color);
        referenceBrush.Freeze();
        // Leave room around the reference so its guard pixels and fractional
        // registration can be captured from a native integer pixel grid.
        const double referencePadding = 16;
        var referenceRoot = new Grid
        {
            ClipToBounds = true, Background = referenceBrush, Width = body.ActualWidth, Height = 100,
            Margin = new Thickness(referencePadding), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        Console.WriteLine($"INFORMATION terminal matched reference paper: expected alpha={expectedPaperAlpha}, brush={livePaper.Color}, opacity={livePaper.Opacity}");
        referenceRoot.Children.Add(reference);
        var referenceHost = new Grid { Background = Brushes.Transparent };
        referenceHost.Children.Add(referenceRoot);
        var p = client.PointToScreen(new Point());
        var window = new Window
        {
            AllowsTransparency = host.AllowsTransparency, Background = host.Background,
            Left = p.X / dpi.DpiScaleX, Top = p.Y / dpi.DpiScaleY,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = body.ActualWidth + 2 * referencePadding, Height = 100 + 2 * referencePadding,
            ShowActivated = false, ShowInTaskbar = false,
            WindowStyle = host.WindowStyle, ResizeMode = host.ResizeMode,
            UseLayoutRounding = host.UseLayoutRounding, FontFamily = host.FontFamily, FontSize = host.FontSize,
            Content = referenceHost
        };
        TextOptions.SetTextFormattingMode(reference, TextOptions.GetTextFormattingMode(body));
        TextOptions.SetTextRenderingMode(reference, TextOptions.GetTextRenderingMode(body));
        TextOptions.SetTextHintingMode(reference, TextOptions.GetTextHintingMode(body));
        try
        {
            Phase("terminal same-surface reference Show");
            window.Show();
            window.UpdateLayout();
            host.UpdateLayout();
            var referenceClient = CaptureClientRoot(referenceRoot);
            var referenceDpi = VisualTreeHelper.GetDpi(referenceClient);
            Phase($"terminal reference coordinates: content={referenceRoot.RenderSize}, HWND root={referenceClient.RenderSize}, content origin in HWND={referenceRoot.TranslatePoint(new Point(), referenceClient)}");
            Require(referenceDpi.DpiScaleX == dpi.DpiScaleX && referenceDpi.DpiScaleY == dpi.DpiScaleY,
                "Marker reference is on a different physical pixel scale.");
            var currentAnchor = Anchor(body, client, terminal);
            var currentView = viewport.TransformToAncestor(client).TransformBounds(new Rect(new Point(), viewport.RenderSize));
            Require(currentAnchor == liveAnchor && currentView == view,
                $"Live coordinate registration changed while opening the reference: [{liveAnchor}, {view}] -> [{currentAnchor}, {currentView}].");
            var initialReferenceAnchor = Anchor(reference, referenceClient, 0);
            // Physically align the reference caret phase by moving only the
            // reference content, not by interpolating already-painted pixels.
            // The source root itself remains untransformed.
            static double PixelPhaseOffset(double distance, double scale) =>
                (Math.Round(distance * scale) - distance * scale) / scale;
            var shift = new Vector(PixelPhaseOffset(initialReferenceAnchor.X - liveAnchor.X, dpi.DpiScaleX),
                PixelPhaseOffset(initialReferenceAnchor.Y - liveAnchor.Y, dpi.DpiScaleY));
            referenceRoot.RenderTransform = new TranslateTransform(shift.X, shift.Y);
            referenceClient.UpdateLayout();
            var referenceAnchor = Anchor(reference, referenceClient, 0);
            var referenceEnd = Anchor(reference, referenceClient, finalLine.Length - 1);
            Require(Math.Abs(referenceAnchor.Y - referenceEnd.Y) < 1 / dpi.DpiScaleY &&
                Math.Abs((end.X - liveAnchor.X) - (referenceEnd.X - referenceAnchor.X)) < 1 / dpi.DpiScaleX,
                "Production marker and reference do not share single-line metrics.");
            // Both captures share a caret-relative grid and retain the live
            // anchor's fractional device-pixel phase; only the reference is
            // translated fractionally. Actual uses its ancestor clips intact.
            const int leftGuard = 4, topGuard = 4;
            var x0 = (int)Math.Floor(liveAnchor.X * dpi.DpiScaleX) - leftGuard;
            var y0 = (int)Math.Floor(liveAnchor.Y * dpi.DpiScaleY) - topGuard;
            var w = (int)Math.Ceiling((end.X - liveAnchor.X + 30) * dpi.DpiScaleX) + leftGuard;
            var h = (int)Math.Ceiling(body.FontSize * 1.65 * dpi.DpiScaleY) + topGuard;
            Phase("terminal registered pixel comparison");
            var referenceX = x0 / dpi.DpiScaleX - liveAnchor.X + referenceAnchor.X;
            var referenceY = y0 / dpi.DpiScaleY - liveAnchor.Y + referenceAnchor.Y;
            Console.WriteLine($"INFORMATION terminal capture origins in HWND: live=({x0 / dpi.DpiScaleX:F4},{y0 / dpi.DpiScaleY:F4}), reference=({referenceX:F4},{referenceY:F4}), pixels={w}x{h}, reference phase shift={shift}, dpi={dpi.DpiScaleX}/{dpi.DpiScaleY}, viewport={view}, anchor={liveAnchor}, reference anchor={referenceAnchor}");
            var expected = Capture(referenceClient, reference, tint, referenceX, referenceY, w, h, dpi, out var referencePaper);
            var actual = Capture(client, body, tint, x0 / dpi.DpiScaleX, y0 / dpi.DpiScaleY, w, h, dpi, out var actualPaper);
            // Independently verify the captured no-ink paper at all reference
            // marker pixels strictly inside the live text viewport. Pixels at
            // or beyond the clip edge remain part of the exact mask comparison,
            // not part of this setup check.
            var checkedPaperPixels = 0;
            int sampleOffset = -1;
            for (var i = 0; i < expected.Length; i++)
            {
                if (expected[i] == 0) continue;
                var center = new Point((x0 + i % w + .5) / dpi.DpiScaleX,
                    (y0 + i / w + .5) / dpi.DpiScaleY);
                if (center.X <= view.Left + 1 / dpi.DpiScaleX || center.X >= view.Right - 1 / dpi.DpiScaleX ||
                    center.Y <= view.Top + 1 / dpi.DpiScaleY || center.Y >= view.Bottom - 1 / dpi.DpiScaleY)
                    continue;
                var offset = i * 4;
                var referencePixel = referencePaper.AsSpan(offset, 4);
                var actualPixel = actualPaper.AsSpan(offset, 4);
                Require(TerminalPaperMatches(referencePixel, actualPixel, expectedPaperAlpha),
                    $"Terminal no-ink paper differs at [{i % w},{i / w}] ({center}): expected alpha={expectedPaperAlpha}, " +
                    $"ref={string.Join(",", referencePixel.ToArray())}, live={string.Join(",", actualPixel.ToArray())}, " +
                    $"BGRA equal={referencePixel.SequenceEqual(actualPixel)}.");
                if (sampleOffset < 0) sampleOffset = offset;
                checkedPaperPixels++;
            }
            Require(checkedPaperPixels > 0, "No interior terminal marker pixels verified equivalent paper.");
            Console.WriteLine($"INFORMATION terminal no-ink paper matched: expected alpha={expectedPaperAlpha}, interior pixels={checkedPaperPixels}, ref BGRA={string.Join(",", referencePaper.AsSpan(sampleOffset, 4).ToArray())}, live BGRA={string.Join(",", actualPaper.AsSpan(sampleOffset, 4).ToArray())}");
            // The original fixture has other lines above the marker. Only
            // ignore rows *above* its independently determined first ink;
            // never ignore a missing or extra bottom row.
            var first = Array.FindIndex(expected, pixel => pixel != 0);
            Require(first >= 0, "The aligned reference contains no marker pixels.");
            Array.Clear(actual, 0, first / w * w);
            var verdict = TerminalMask.Compare(expected, actual, w, out var expectedLast, out var actualLast);
            Require(expectedLast >= topGuard && expectedLast < h - 1,
                "The reference marker has no complete painted tail inside the comparison grid.");
            if (verifyNegativeControl)
            {
                // Perform an actual WPF ancestor clip and capture again, on
                // the same registered pixel grid. A synthetic boolean crop
                // alone would not exercise the brush/raster/clip pipeline.
                Phase("terminal reference: physical one-row ancestor clip");
                var cutoffInClient = new Point(referenceX, referenceY + expectedLast / dpi.DpiScaleY);
                var cutoffPoint = referenceClient.TranslatePoint(cutoffInClient, referenceRoot);
                var cutoff = cutoffPoint.Y;
                var roundTrip = referenceRoot.TranslatePoint(cutoffPoint, referenceClient);
                Require(Math.Abs(roundTrip.Y - cutoffInClient.Y) < 1e-6,
                    "The reference clip must round-trip to the original physical row.");
                Require(cutoff > 0 && cutoff < referenceRoot.ActualHeight,
                    "The reference clip boundary is outside its layout.");
                var originalClip = referenceRoot.Clip;
                byte[] clipped;
                try
                {
                    referenceRoot.Clip = new RectangleGeometry(new Rect(0, 0, referenceRoot.ActualWidth, cutoff));
                    clipped = Capture(referenceClient, reference, tint, referenceX, referenceY, w, h, dpi, out _);
                }
                finally { referenceRoot.Clip = originalClip; }
                var clipVerdict = TerminalMask.Compare(expected, clipped, w, out _, out var clippedLast);
                var expectedOneRowClip = expected.ToArray();
                Array.Clear(expectedOneRowClip, expectedLast * w, w);
                Require(clipVerdict == TerminalMaskResult.BottomRowsMissing && clipped.AsSpan().SequenceEqual(expectedOneRowClip),
                    $"One-device-pixel ancestor clip was not isolated: ref={expectedLast}, clipped={clippedLast}, verdict={clipVerdict}.");
                Console.WriteLine($"INFORMATION terminal physical one-row ancestor clip detected: reference={expectedLast}, clipped={clippedLast}, verdict={clipVerdict}");
            }
            var lastVisible = view.Bottom * dpi.DpiScaleY - y0;
            Console.WriteLine($"INFORMATION terminal mask={verdict}: ref={expectedLast}, live={actualLast}, viewport-bottom={lastVisible:F2}");
            var description = verdict == TerminalMaskResult.BottomRowsMissing
                ? (Math.Abs(lastVisible - (actualLast + 1)) <= 1
                    ? "lower viewport edge agrees with missing suffix"
                    : "matching prefix loses bottom rows away from reported viewport edge")
                : verdict == TerminalMaskResult.OtherMismatch
                    ? "different aligned shape; raster/environment mismatch or other drawing fault, not established clipping"
                    : "aligned mask matched";
            Require(verdict == TerminalMaskResult.Match,
                $"Terminal ink {verdict}: ref={expectedLast}, live={actualLast}, viewport-bottom={lastVisible:F2}; {description}.");
        }
        finally
        {
            window.Close();
            body.Foreground = old;
        }
        Phase("terminal registered pixels complete");
    }

    private static FrameworkElement CaptureClientRoot(FrameworkElement content)
    {
        // The panel can be bottom-aligned inside its HWND. Use the native
        // presentation root, never the panel's local render coordinates.
        var client = PresentationSource.FromVisual(content)?.RootVisual as FrameworkElement
            ?? throw new InvalidOperationException("The capture content is not in a WPF HWND.");
        Require(VisualTreeHelper.GetParent(client) is null &&
            VisualTreeHelper.GetOffset(client) == new Vector() &&
            (VisualTreeHelper.GetTransform(client) is null or { Value.IsIdentity: true }),
            "The capture HWND root must use unshifted client coordinates.");
        return client;
    }

    private static Point Anchor(TextBox box, FrameworkElement captureRoot, int index)
    {
        Phase($"terminal native caret request {index}");
        var caret = box.GetRectFromCharacterIndex(index, trailingEdge: false);
        Require(!caret.IsEmpty && double.IsFinite(caret.X) && double.IsFinite(caret.Y),
            "Native TextBox did not return a terminal character position.");
        return box.TranslatePoint(caret.TopLeft, captureRoot);
    }

    private static ScrollContentPresenter? FindPresenter(DependencyObject control)
    {
        if (control is ScrollContentPresenter viewport) return viewport;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(control); i++)
            if (FindPresenter(VisualTreeHelper.GetChild(control, i)) is { } found)
                return found;
        return null;
    }

    private static bool TerminalPaperMatches(ReadOnlySpan<byte> reference, ReadOnlySpan<byte> actual, byte expectedAlpha) =>
        reference.Length == 4 && actual.Length == 4 && reference[3] == expectedAlpha &&
        reference.SequenceEqual(actual);

    private static byte[] Capture(FrameworkElement root, TextBox body, Brush tint,
        double x, double y, int w, int h, DpiScale dpi, out byte[] paper)
    {
        // Subtract a no-ink control drawn on this exact surface, preserving
        // clips, paper and the same subpixel grid in both capture pairs.
        body.Foreground = Brushes.Transparent;
        paper = CaptureTerminalPixels(root, x, y, w, h, dpi);
        body.Foreground = tint;
        var ink = CaptureTerminalPixels(root, x, y, w, h, dpi);
        var mask = new byte[w * h];
        for (var i = 0; i < mask.Length; i++)
        {
            var j = i * 4;
            var blue = ink[j] - paper[j];
            var green = ink[j + 1] - paper[j + 1];
            var red = ink[j + 2] - paper[j + 2];
            mask[i] = Math.Min(blue, red) - green >= 42 ? (byte)1 : (byte)0;
        }
        return mask;
    }

    private static bool IsOnSurface(DependencyObject? hit, FrameworkElement surface)
    {
        for (var ancestor = hit; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            if (ReferenceEquals(ancestor, surface)) return true;
        return false;
    }

    private static byte[] CaptureInteriorPixel(FrameworkElement root, FrameworkElement surface, Point local, DpiScale dpi)
    {
        AwaitRenderPass(root);
        var point = surface.TranslatePoint(local, root);
        int x = (int)Math.Floor(point.X * dpi.DpiScaleX), y = (int)Math.Floor(point.Y * dpi.DpiScaleY);
        var center = new Point((x + .5) / dpi.DpiScaleX, (y + .5) / dpi.DpiScaleY);
        var hit = VisualTreeHelper.HitTest(root, center)?.VisualHit;
        Require(IsOnSurface(hit, surface), $"Terminal preflight pixel {center} is not on its intended surface {surface.GetType().Name}.");
        // Use the same actual-root direct-capture physical pixel grid, after
        // the render barrier and the pixel-center surface check.
        return CopyTerminalPixels(root, x / dpi.DpiScaleX, y / dpi.DpiScaleY, 1, 1, dpi);
    }

    private static void AwaitRenderPass(FrameworkElement root)
    {
        // WPF schedules mutable Freezable/Animatable resource updates for
        // the next UI-thread render, not just UpdateLayout(). Registering
        // Rendering requests such a pass; the event occurs BEFORE render.
        // Complete only in a subsequent dispatcher callback, after the
        // rendering handler has returned. No polling or retry-to-pass.
        root.UpdateLayout();
        var dispatcher = root.Dispatcher;
        var frame = new DispatcherFrame();
        bool observed = false, completed = false;
        EventHandler onRender = null!;
        DispatcherOperation? completion = null;
        onRender = (_, _) =>
        {
            CompositionTarget.Rendering -= onRender;
            observed = true;
            completion = dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                completed = true;
                frame.Continue = false;
            }));
        };
        var timeout = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
            { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) => frame.Continue = false;
        try
        {
            CompositionTarget.Rendering += onRender;
            timeout.Start();
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
            CompositionTarget.Rendering -= onRender;
            if (!completed) completion?.Abort();
        }
        Require(observed && completed, "A WPF render/resource update barrier did not complete before terminal capture.");
        root.UpdateLayout();
    }

    private static byte[] CaptureTerminalPixels(FrameworkElement root, double x, double y, int w, int h, DpiScale dpi)
    {
        AwaitRenderPass(root);
        return CopyTerminalPixels(root, x, y, w, h, dpi);
    }

    private static byte[] CopyTerminalPixels(FrameworkElement root, double x, double y, int w, int h, DpiScale dpi)
    {
        if (root is not Window window)
            throw new LayoutCheckFailure("Terminal capture must use the actual native Window root.");
        var (clientWidth, clientHeight) = NativeDesktop.ClientSize(window);
        double deviceX = x * dpi.DpiScaleX, deviceY = y * dpi.DpiScaleY;
        int px = (int)Math.Round(deviceX), py = (int)Math.Round(deviceY);
        Require(Math.Abs(deviceX - px) < 1e-6 && Math.Abs(deviceY - py) < 1e-6 &&
            clientWidth > 0 && clientHeight > 0 && w > 0 && h > 0,
            $"Terminal capture grid is not integral: ({deviceX},{deviceY}), client={clientWidth}x{clientHeight}.");
        // Directly render the unshifted native root, as in the live paper
        // sample test. CopyPixels preserves the actual Pbgra32 bytes without
        // introducing a second VisualBrush composition or interpolation.
        var raster = new RenderTargetBitmap(clientWidth, clientHeight,
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        raster.Render(root);
        var result = new byte[w * h * 4];
        int left = Math.Max(0, px), top = Math.Max(0, py);
        int right = Math.Min(clientWidth, px + w), bottom = Math.Min(clientHeight, py + h);
        int copyWidth = right - left, copyHeight = bottom - top;
        if (copyWidth <= 0 || copyHeight <= 0) return result;
        var crop = new byte[copyWidth * copyHeight * 4];
        raster.CopyPixels(new Int32Rect(left, top, copyWidth, copyHeight), crop, copyWidth * 4, 0);
        for (int row = 0; row < copyHeight; row++)
            Buffer.BlockCopy(crop, row * copyWidth * 4, result,
                ((top - py + row) * w + left - px) * 4, copyWidth * 4);
        // A guard outside the actual native client remains transparent; it is
        // never filled from the reference or removed from the mask comparison.
        return result;
    }

    private sealed class LayoutCheckFailure(string message) : Exception(message) { }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new LayoutCheckFailure(message);
    }
}
