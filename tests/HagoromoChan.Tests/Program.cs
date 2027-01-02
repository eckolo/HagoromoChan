using HagoromoChan.Contracts;
using HagoromoChan.Testing;
using HagoromoChan.Relay;
using Microsoft.Data.Sqlite;

if (args is ["--preview-m05"])
{
    Environment.ExitCode = await M05LocalPreview.RunAsync();
    return;
}

try
{
TestDiagnostic.ConfigureRedirectedConsole();
var tests = new (string Id, string Name, Action Run)[]
{
    ("Core.TestDiagnostics", "Caught test exceptions separate severity summaries from Debug stack traces", CheckTestDiagnostics),
    ("Core.CloudConversationChecks.CatalogIdentityAndRestart", "Cloud conversation registry is scoped, title-independent and restart-safe", CloudConversationChecks.CatalogIdentityAndRestart),
    ("Core.CloudTitleEvidenceChecks.ProvisionalTitleAndProject", "Provisional title is visible and separately versioned, reconciles safely", CloudTitleEvidenceChecks.ProvisionalTitleAndProject),
    ("Core.CloudTitleEvidenceChecks.LegacyPromotedRevision", "A legacy promoted revision retains the unresolved title marker", CloudTitleEvidenceChecks.LegacyPromotedRevision),
    ("Core.CloudTitleEvidenceChecks.IndependentTitleMatch", "Independent title match preserves actual list and title revisions", CloudTitleEvidenceChecks.IndependentTitleMatch),
    ("Core.CloudConversationChecks.IndependentProjectNameEvidence", "Project title revisions are independent of conversation updates, scoped and restart-safe", CloudConversationChecks.IndependentProjectNameEvidence),
    ("Core.CloudConversationChecks.CatalogPagination", "Initial cloud catalog follows empty continuation pages and validates scope", CloudConversationChecks.CatalogPagination),
    ("Core.CloudConversationChecks.HistoryEvidenceAndUnknownFinality", "Known rows, omitted bodies, uncertain finality, verified promotion and rollback isolation", CloudConversationChecks.HistoryEvidenceAndUnknownFinality),
    ("Core.CloudConversationChecks.HistoryPagesAndIsolation", "Cloud history keyset pages are exact, atomic and isolated from Dot", CloudConversationChecks.HistoryPagesAndIsolation),
    ("Core.CloudConversationChecks.CatalogMetadataAndDisplayExcerpt", "Catalog coverage is separate from metadata and multiline previews are lossless in history", CloudConversationChecks.CatalogMetadataAndDisplayExcerpt),
    ("Core.CloudConversationChecks.ProjectionOrderingAndSelection", "Cloud metadata and cached history share the existing conversation projection", CloudConversationChecks.ProjectionOrderingAndSelection),
    ("Core.CloudConversationChecks.PersistedRangeAndUnread", "Verified history range and new assistant unread state persist atomically", CloudConversationChecks.PersistedRangeAndUnread),
    ("Core.CloudConversationChecks.UnreadOutsideRestoredWindow", "Unread outside a restored history window is scoped, counted and not read until loaded", CloudConversationChecks.UnreadOutsideRestoredWindow),
    ("Core.CloudConversationChecks.UnknownObservationDoesNotReplayHistory", "Initial unknown observation and older backfill never manufacture unread", CloudConversationChecks.UnknownObservationDoesNotReplayHistory),
    ("Core.CloudConversationChecks.AuthorizedReadSession", "Authorized cloud reader enumerates scoped visible identities and reads exact history pages", CloudConversationChecks.AuthorizedReadSession),
    ("Core.CloudConversationChecks.CatalogResumeAndAuthorizedRescan", "Catalog resumes exact cursor and a recent rescan request cannot pretend full coverage", CloudConversationChecks.CatalogResumeAndAuthorizedRescan),
    ("Core.CloudConversationChecks.DisjointCacheDoesNotFakeContinuity", "Disjoint saved history cannot pretend to be a continuous current history page", CloudConversationChecks.DisjointCacheDoesNotFakeContinuity),
    ("Core.CloudConversationChecks.OlderPageTimestampTies", "Older history cursor validation is independent of opaque IDs at equal time", CloudConversationChecks.OlderPageTimestampTies),
    ("Core.CloudConversationChecks.LateCloudReadAfterScopeChange", "Late cloud read results cannot change the new authorization session", CloudConversationChecks.LateCloudReadAfterScopeChange),
    ("Core.CloudConversationChecks.CloudReaderMailboxContract", "Reader mailbox scopes exact operations, deduplicates replies and rejects late data", CloudConversationChecks.CloudReaderMailboxContract),
    ("Core.CloudConversationChecks.CloudSyncStatusPresentation", "Compact cloud status distinguishes enumeration, failure, continuation and history progress", CloudConversationChecks.CloudSyncStatusPresentation),
    ("Core.CloudConversationChecks.CloudReaderMailboxDeadline", "Reader mailbox expires unanswered operations without accepting stale data", CloudConversationChecks.CloudReaderMailboxDeadline),
    ("Core.CloudConversationChecks.CloudReaderChunkedResult", "Bounded exact cloud result fragments validate the digest, scope, expiry, retries and complete Japanese JSON", CloudConversationChecks.CloudReaderChunkedResult),
    ("Core.CloudConversationChecks.IndependentReaderProtocol", "Dedicated verified reader event and exact MCP results remain isolated from Dot", CloudConversationChecks.IndependentReaderProtocol),
    ("Core.CloudConversationChecks.SharedReaderProtocol", "Explicit shared plugin mode retains normal and Work subscriptions while routing reader requests independently", CloudConversationChecks.SharedReaderProtocol),
    ("Core.CloudConversationChecks.ReaderGrantNormalStartup", "Normal profile startup enables local reader binding by default without changing Dot authentication", CloudConversationChecks.ReaderGrantNormalStartup),
    ("Core.CloudConversationChecks.ReaderGrantConnectionModes", "Shared reader is explicit and mode changes revoke legacy grants", CloudConversationChecks.ReaderGrantConnectionModes),
    ("Core.CloudConversationChecks.ReaderRegistrationRestart", "Verified reader registration restores only the matching live grant with a new session", CloudConversationChecks.ReaderRegistrationRestart),
    ("Core.CloudConversationChecks.ReaderGrantRevocation", "Reader grant revocation detaches projection and initial catalog switches to recent checks", CloudConversationChecks.ReaderGrantRevocation),
    ("Core.CloudConversationChecks.BoundedRecentCatalogAndDurableCandidates", "Recent catalog checks retain unobserved identities and durable change candidates", CloudConversationChecks.BoundedRecentCatalogAndDurableCandidates),
    ("Core.CloudConversationChecks.CatchupStagesAndResolvesExactRevision", "Catch-up across bounded passes retains intermediate answers and resolves only its exact revision", CloudConversationChecks.CatchupStagesAndResolvesExactRevision),
    ("Core.CloudConversationChecks.PartialHistoryKeepsVerifiedRangeAndRecovery", "Partial history exposes identified rows without certifying missing spans and reconciles safely", CloudConversationChecks.PartialHistoryKeepsVerifiedRangeAndRecovery),
    ("Core.CloudConversationChecks.SinglePartialHistoryCanPageAfterRepeatedRefresh", "One-row partial history retains its provider cursor across recent refreshes", CloudConversationChecks.SinglePartialHistoryCanPageAfterRepeatedRefresh),
    ("Core.CloudConversationChecks.PartialCatchupContinuesAndRejectsForeignData", "Partial empty pages follow actual cursors without relaxing identity", CloudConversationChecks.PartialCatchupContinuesAndRejectsForeignData),
    ("Core.CloudConversationChecks.CatchupRejectsIncompleteAndRestarts", "Catch-up rejects incomplete pages and restarts from latest after authorization change", CloudConversationChecks.CatchupRejectsIncompleteAndRestarts),
    ("Core.CloudConversationChecks.ManualLatestCatchupBeforeCatalogChange", "Manual latest refresh cannot skip intervening answers before metadata changes", CloudConversationChecks.ManualLatestCatchupBeforeCatalogChange),
    ("Core.CloudConversationChecks.CloudRecoveryRequiresSameSessionAndIntent", "Transient cloud recovery requires the identical authenticated session and unchanged user intent", CloudConversationChecks.CloudRecoveryRequiresSameSessionAndIntent),
    ("Core.CloudConversationChecks.CloudHistoryHttpAcceptsBeforeProviderCompletes", "Local history acknowledgement does not cancel delayed provider work", CloudConversationChecks.CloudHistoryHttpAcceptsBeforeProviderCompletes),
    ("Core.CloudConversationChecks.CloudReadLoopback", "Local cloud read view and selection accept only an active authorized session", CloudConversationChecks.CloudReadLoopback),
    ("Core.CloudImportChecks.LocalRoutes", "Cloud import operations retain old-client route aliases", CloudImportChecks.LocalRoutes),
    ("Core.CloudImportChecks.Run", "imports preserve Dot isolation, exact retries and source identity", CloudImportChecks.Run),
    ("Core.CloudImportChecks.PreviewSeed", "preview fixtures persist separately without touching Dot", CloudImportChecks.PreviewSeed),
    ("Core.CloudImportChecks.WorkWake", "scoped Work wake cannot claim another operation or alter the Dot subscription", CloudImportChecks.WorkWake),
    ("Core.CloudImportChecks.WorkWakeDurable", "Work subscription and signing rotation survive restart independently", CloudImportChecks.WorkWakeDurable),
    ("Core.CloudImportChecks.DefaultMcp", "default MCP advertises scoped import and preserves the legacy tools", CloudImportChecks.DefaultMcp),
    ("Core.Persistence", "Messages and channel binding persist across a restart", Persistence),
    ("Core.AttachmentStorageChecks.PersistenceAndBinding", "Attachment snapshot stays intact, scoped and idempotent across restart", AttachmentStorageChecks.PersistenceAndBinding),
    ("Core.AttachmentPreviewChecks.HeadersAndBudget", "Preview requires matching bounded PNG or JPEG dimensions", AttachmentPreviewChecks.HeadersAndBudget),
    ("Core.AttachmentDraftSelectionChecks.PickerAndDropShareSelection", "Attachment picker and drop append without duplicates or partial overflow", AttachmentDraftSelectionChecks.PickerAndDropShareSelection),
    ("Core.AttachmentStorageChecks.ExpiryAndMemoryBudget", "Prepared attachments expire and share a bounded memory budget", AttachmentStorageChecks.ExpiryAndMemoryBudget),
    ("Core.AttachmentStorageChecks.CommitAndNegotiateDelivery", "Attachment commits are atomic and wait for a capable subscriber", AttachmentStorageChecks.CommitAndNegotiateDelivery),
    ("Core.AttachmentStorageChecks.AuthorizedMcpRead", "MCP reads bounded exact file bytes only for the active subscribed request", AttachmentStorageChecks.AuthorizedMcpRead),
    ("Core.AttachmentStorageChecks.MappedIncomingAttachments", "MCP staged files attach only to their destination and survive safe reply/send retries", AttachmentStorageChecks.MappedIncomingAttachments),
    ("Core.AttachmentStorageChecks.AttachmentPendingReplay", "Pending attachment-only sends preserve destination across reload without a text-only fallback", AttachmentStorageChecks.AttachmentPendingReplay),
    ("Core.AttachmentStorageChecks.InvalidSnapshotsAndRollback", "Attachment rejection preserves the message and delivery transaction boundary", AttachmentStorageChecks.InvalidSnapshotsAndRollback),
    ("Core.Idempotency", "Identical sends and replies are idempotent, conflicting retries fail", Idempotency),
    ("Core.Validation", "Invalid messages and reply destinations are rejected atomically", Validation),
    ("Core.Pagination", "Paged cursors preserve every message without repeating it", Pagination),
    ("Core.DurableRetries", "Retry timing, attempts and event identity survive restart", DurableRetries),
    ("Core.QueuedBeforeSubscription", "Pre-subscription messages wait, then follow the first subscription", QueuedBeforeSubscription),
    ("Core.ExpiredSubscription", "Expired and revoked subscriptions stop delivery", ExpiredSubscription),
    ("Core.SubscriptionBinding", "Pending messages cannot be redirected to another subscriber", SubscriptionBinding),
    ("Core.ReplyBeforeReceipt", "A reply racing webhook receipt never regresses or gets sent again", ReplyBeforeReceipt),
    ("Core.MessageBodyChecks.BoundedLosslessPages", "MCP body pages preserve the source within the serialized byte budget", MessageBodyChecks.BoundedLosslessPages),
    ("Core.MessageBodyChecks.ReferenceWorkflow", "Long message reference keeps one event, one history row and its normal reply", MessageBodyChecks.ReferenceWorkflow),
    ("Core.MessageBodyChecks.LoopbackSubmission", "Loopback HTTP preserves a long draft and rejects unsupported or oversized submissions", MessageBodyChecks.LoopbackSubmission),
    ("Core.MessageBodyChecks.ExistingSubscriptionNegotiation", "Normal restart, opt-in and withdrawal preserve the existing subscription and queued messages", MessageBodyChecks.ExistingSubscriptionNegotiation),
    ("Core.ContextSnapshot", "Context includes the request and only messages known at its creation", ContextSnapshot),
    ("Core.ManualRetries", "Manual retry resets transient failures while preserving terminal failures", ManualRetries),
    ("Core.LateFailureAfterManualRetry", "A late failure cannot undo manual retry, including after restart", LateFailureAfterManualRetry),
    ("Core.LateFailureAfterRenewal", "A late failure using an old key cannot undo verified renewal", LateFailureAfterRenewal),
    ("Core.HistoryPresentationChecks.HeaderActionOrder", "History header placement classes and all visibility subsets", HistoryPresentationChecks.HeaderActionOrder),
    ("Core.HistoryPresentationChecks.ThreadSummaryTimes", "Thread summaries show only actual original utterance times", HistoryPresentationChecks.ThreadSummaryTimes),
    ("Core.HistoryPresentationChecks.ThreadedHistoryAndDrafts", "Grouped history, detail, chronology and thread-specific drafts", HistoryPresentationChecks.ThreadedHistoryAndDrafts),
    ("Core.ThreadMembership", "Thread membership survives restart without changing reply pairing", ThreadMembershipPersistence),
    ("Core.ThreadMovement", "Thread moves persist and replay without changing history or reply identity", ThreadMovement),
    ("Core.GenerationMigration", "Schema v1 upgrades preserve messages and pending delivery state", GenerationMigration),
    ("Core.ConcurrentRetries", "Concurrent retries commit one user message and one answer", ConcurrentRetries),
    ("Core.ProtocolChecks.RunAll", "MCP protocol, signatures, secure callbacks and two-turn conversation", ProtocolChecks.RunAll),
    ("Core.ProactiveChecks.StorePersistence", "Standalone messages persist without changing request or subscription identity", ProactiveChecks.StorePersistence),
    ("Core.ProactiveChecks.ValidityAndConcurrentRetry", "Standalone input validation and concurrent retries are safe", ProactiveChecks.ValidityAndConcurrentRetry),
    ("Core.ProactiveChecks.McpTool", "MCP standalone message tool is isolated from existing replies", ProactiveChecks.McpTool),
    ("Core.ProactiveChecks.DesktopUnread", "Standalone messages share unread persistence without duplicate notifications", ProactiveChecks.DesktopUnread),
    ("Core.ReaderWorkActivity.Contract", "Reader observation authority and absolute lease", ReaderWorkActivityChecks.Contract),
    ("Core.ReaderWorkActivity.Coordinator", "Real local mailbox receipt, explicit scope and IO exclusion", ReaderWorkActivityChecks.Coordinator),
    ("Core.WorkActivity.Paths", "Accepted artwork and actual preview timing, every phase", WorkActivityChecks.Paths),
    ("Core.ReaderWorkActivity.Playback", "Authorized reader playback and interruption", ReaderWorkActivityChecks.Playback),
    ("Core.MotionPreview.Contract", "One-shot timing and explicit buffer options", MotionPreviewChecks.Contract),
    ("Core.MotionPreview.Definitions", "All registered motion clips share validated timelines", MotionPreviewChecks.FirstClassDefinitions),
    ("Core.MotionPreview.Catalog", "Documented preview commands match their definitions", MotionPreviewChecks.Catalog),
    ("Core.CharacterReactionTests.Inbox", "Initial history, partial reads and duplicate replies do not replay reactions", CharacterReactionTests.Inbox),
    ("Core.CharacterReactionTests.Playback", "Character reactions preserve priority, interaction suspension and expiration", CharacterReactionTests.Playback),
    ("Core.CharacterReactionTests.ConversationGestures", "Opening and dismissing preserve finite gestures and drop stale queued visibility", CharacterReactionTests.ConversationGestures),
    ("Core.CharacterReactionTests.CloseDuringMessage", "Short press and menus hold finite playback, drag and motion-off cancel", CharacterReactionTests.CloseDuringMessage),
    ("Core.CharacterReactionTests.QuickCloseUnstartedGreeting", "Explicit close skips only an unstarted greeting", CharacterReactionTests.QuickCloseUnstartedGreeting),
    ("Core.CharacterReactionTests.LocalMascotActions", "Local mascot gestures use shared playback without delaying input", CharacterReactionTests.LocalMascotActions),
    ("Core.CharacterReactionTests.Unread", "Unread rest follows reconciled IDs and yields only at valid phases", CharacterReactionTests.Unread),
    ("Core.CharacterReactionTests.Waiting", "Thinking and direct gaze respect boundaries, restart and settle matching replies", CharacterReactionTests.Waiting),
    ("Core.CharacterReactionTests.ActionBoundariesAndShutdown", "Indexed idle expressions and bounded idempotent shutdown", CharacterReactionTests.ActionBoundariesAndShutdown),
    ("Core.CharacterReactionTests.StandardIdleSelection", "Quiet intervals, weights, cooldowns and no-op slots", CharacterReactionTests.StandardIdleSelection),
    ("Core.CharacterReactionTests.ContextualInferenceContract", "Bounded optional selection rejects stale, unoffered and invalid results", CharacterReactionTests.ContextualInferenceContract),
    ("Core.CharacterReactionTests.ContextualRankOnlyInference", "Rank-only inference cannot change local action admission or consult an adapter for singleton states", CharacterReactionTests.ContextualRankOnlyInference),
    ("Core.AssistantContextRefreshChecks.Scheduling", "Coarse assistant context refresh gate, exact outcome and cooldown", AssistantContextRefreshChecks.Scheduling),
    ("Core.AssistantContextRefreshChecks.LongRun", "Bounded background refresh without motion-dependent wake", AssistantContextRefreshChecks.LongRun),
    ("Core.AssistantContextLocalChecks.ActivationAndObservation", "Local assistant context startup opt-in and fixed cross-process lease", AssistantContextLocalChecks.ActivationAndObservation),
    ("Core.AssistantContextLocalChecks.HeldBackgroundContinuity", "Retain last accepted art background without extending actual lease", AssistantContextLocalChecks.HeldBackgroundContinuity),
    ("Core.AssistantContextLocalChecks.CoarsePresentationRefresh", "Coarse local presentation gate uses validated scope not held art", AssistantContextLocalChecks.CoarsePresentationRefresh),
    ("Core.AssistantContextLocalChecks.AutomaticReservationSharedGate", "Candidate automatic and manual requests share exact relay gate", AssistantContextLocalChecks.AutomaticReservationSharedGate),
    ("Core.AssistantContextLocalChecks.HttpRoundTrip", "Local authenticated assistant context HTTP and MCP fixture round trip", AssistantContextLocalChecks.HttpRoundTrip),
    ("Core.AssistantContextExchangeChecks.ReservationDeadline", "Single anchored operation window and authorization expiry", AssistantContextExchangeChecks.ReservationDeadline),
    ("Core.AssistantContextExchangeChecks.Protocol", "Independent signed context wake and exact result, local grant and ordinary route regression", AssistantContextExchangeChecks.Protocol),
    ("Core.AssistantContextWitnessChecks.ExactPipeline", "Historical correlation from relay to desktop to selection without live resurrection", AssistantContextWitnessChecks.ExactPipeline),
    ("Core.AssistantContextWitnessChecks.RetentionAndFailure", "Bounded per-profile diagnostic retention and safe failure", AssistantContextWitnessChecks.RetentionAndFailure),
    ("Core.AssistantContextChecks.Contract", "Assistant context closed schema and observed versus expressive fields", AssistantContextChecks.Contract),
    ("Core.AssistantContextChecks.FreshnessAndCorrelation", "Assistant context lease rejects replay, expired and mismatched evidence", AssistantContextChecks.FreshnessAndCorrelation),
    ("Core.AssistantContextChecks.RuntimeIntervalSelection", "Actual desktop optional idle uses bounded background without changing admission", AssistantContextChecks.RuntimeIntervalSelection),
    ("Core.AssistantContextChecks.IntervalPolicy", "Interval background changes eligible relative choices without changing admission", AssistantContextChecks.IntervalPolicy),
    ("Core.CharacterReactionTests.ContextualNonIdleOpportunities", "Observed browsing, waiting, directed gaze and Reader do not invent rankable opportunities", CharacterReactionTests.ContextualNonIdleOpportunities),
    ("Core.CharacterReactionTests.ContextualAdmissionAndRelativeWeights", "Typed motion admission and relative history weighting preserve eligible sets and still mass", CharacterReactionTests.ContextualAdmissionAndRelativeWeights),
    ("Core.CharacterReactionTests.ContextualDesktopRuntimeBinding", "Ordinary desktop factory uses the comparison relative policy and preserves custom compatibility", CharacterReactionTests.ContextualDesktopRuntimeBinding),
    ("Core.CharacterReactionTests.ContextualExpandedIdleTiltRuntime", "Actual desktop runtime offers the two existing tilt cells without simulating a menu event", CharacterReactionTests.ContextualExpandedIdleTiltRuntime),
    ("Core.CharacterReactionTests.ContextualRelativeRuntime", "History relative choice runs through actual playback with unchanged gates and fixed long trajectories", CharacterReactionTests.ContextualRelativeRuntime),
    ("Core.CharacterReactionTests.ContextualRecentPlaybackHistory", "Actual recent playback history changes bounded optional choices without affecting priority", CharacterReactionTests.ContextualRecentPlaybackHistory),
    ("Core.CharacterReactionTests.ContextualObservationEvidence", "Actual movement and authoritative reply evidence are fresh without implying a motion", CharacterReactionTests.ContextualObservationEvidence),
    ("Core.CharacterReactionTests.ContextualIdlePlayback", "Ordinary eligible triggers and no-action respect deterministic fallback, input and arrival", CharacterReactionTests.ContextualIdlePlayback),
    ("Core.CharacterReactionTests.StandardIdlePlayback", "Standard idle shares playback and yields to activity, arrivals and shutdown", CharacterReactionTests.StandardIdlePlayback),
    ("Core.CharacterReactionTests.UnreadIdleBlink", "Unread blink preserves pose, gaze schedule, arrivals and custom packs", CharacterReactionTests.UnreadIdleBlink),
    ("Core.CharacterReactionTests.MotionPreferences", "System, app-only and disabled motion preferences preserve prior choices", CharacterReactionTests.MotionPreferences),
    ("Core.CursorGazeTests.Proximity", "Nearby cursors hold the gaze across distance and DPI boundaries", CursorGazeTests.Proximity),
    ("Core.CursorGazeTests.PanelActivity", "Panel input immediately redirects the gaze and repeated interaction extends it", CursorGazeTests.PanelActivity),
    ("Core.ScrollGestureLeaseChecks.BoundedOwnership", "SSP wheel ownership is origin-scoped, expiring and deliberately cancellable", ScrollGestureLeaseChecks.BoundedOwnership),
        ("Core.ConnectionStatusPresentationChecks.ObservationAndDisplay", "Current connection status separates wait, unknown, errors and unread", ConnectionStatusPresentationChecks.ObservationAndDisplay),
        ("Core.ScrollGestureLeaseChecks.HistoryBoundaryAndPosition", "History gesture boundary and loaded scroll position", ScrollGestureLeaseChecks.HistoryBoundaryAndPosition),
    ("Core.DesktopUiChecks.Placement", "Desktop overlay placement and work-area bounds", DesktopUiChecks.Placement),
    ("Core.DesktopUiChecks.HistoryReadGestures", "History activation and effective navigation clear only laid-out answer IDs", DesktopUiChecks.HistoryReadGestures),
    ("Core.DesktopUiChecks.Preferences", "Desktop unread checkpoints and preferences survive restart", DesktopUiChecks.Preferences),
    ("Core.DesktopUiChecks.CheckpointIdentity", "Desktop checkpoint detects a replaced history and ignores unconfirmed pages", DesktopUiChecks.CheckpointIdentity),
    ("Core.HistoryPresentationChecks.RecentRange", "Manual collapse admits more recent cards without automatic collapse feeding back", HistoryPresentationChecks.RecentRange),
    ("Core.HistoryPresentationChecks.IdleDisplay", "History idle warning, contiguous unread suffix, return and off setting", HistoryPresentationChecks.IdleDisplay),
    ("Core.HistoryPresentationChecks.Bookmarks", "Bookmark persistence, grouped union, exact projection and display-only idle protection", HistoryPresentationChecks.Bookmarks),
    ("Core.CloudConversationChecks.BookmarkCacheAuthorization", "Exact cached bookmarks stay inside currently observed authorized scope and never change history cursors", CloudConversationChecks.BookmarkCacheAuthorization),
    ("Core.CloudConversationChecks.BookmarkUnreadReceiptBoundary", "Normal read cannot consume a cached bookmark outside the normal window; explicit verified bookmark read is independent", CloudConversationChecks.BookmarkUnreadReceiptBoundary),
    ("Core.HistoryPresentationChecks.PreviewPreferences", "History display preferences persist and invalid values use defaults", HistoryPresentationChecks.PreviewPreferences),
    ("Core.ConversationUiChecks.DraftHeightAndLosslessPages", "Long bubble draft grows, then pages losslessly within chrome and DPI budgets", ConversationUiChecks.DraftHeightAndLosslessPages),
    ("Core.TerminalMaskChecks.Run", "Terminal mask distinguishes fixed-grid crop from raster mismatch", TerminalMaskChecks.Run),
    ("Core.ConversationUiChecks.BubbleBodyAndFinalLine", "Bubble chrome, device-pixel budgets and final-line page boundaries", ConversationUiChecks.BubbleBodyAndFinalLine),
    ("Core.ConversationUiChecks.LosslessPages", "Conversation text pages preserve Japanese, Unicode, newlines and long unbroken text", ConversationUiChecks.LosslessPages),
    ("Core.ConversationUiChecks.StackNavigation", "Conversation stack expands upward and contracts without dropping stored messages", ConversationUiChecks.StackNavigation),
    ("Core.ConversationUiChecks.FixedZoneAndSourceSize", "Conversation zone is independent of content and mascot never upscales", ConversationUiChecks.FixedZoneAndSourceSize),
    ("Core.ConversationUiChecks.PreferencesMigration", "Display preference migration makes the former large size standard", ConversationUiChecks.PreferencesMigration),
    ("Core.ConversationUiChecks.IndependentVisibility", "Input and conversation history toggle independently", ConversationUiChecks.IndependentVisibility),
    ("Core.ConversationUiChecks.RetainedHistoryCards", "History navigation retains surviving cards", ConversationUiChecks.RetainedHistoryCards),
    ("Core.ConversationUiChecks.NearbyAuxiliaryWindows", "Auxiliary surfaces remain adjacent to the mascot", ConversationUiChecks.NearbyAuxiliaryWindows),
    ("Core.ConversationUiChecks.MascotStatusWidth", "Status width follows mascot size without obscuring open conversation", ConversationUiChecks.MascotStatusWidth),
    ("Core.RuntimeProfileChecks.Resolve", "Runtime profiles inherit and overlay settings consistently", RuntimeProfileChecks.Resolve),
    ("Core.RuntimeControlChecks.SnapshotIdentity", "Runtime snapshots are scoped to the current session and time", RuntimeControlChecks.SnapshotIdentity),
    ("Core.RuntimeControlChecks.CommandProtocol", "Runtime control validates commands and acknowledgements without an OS pipe", RuntimeControlChecks.CommandProtocol),
    ("Core.RuntimeControlChecks.WindowsArgumentQuoting", "Windows argument quoting handles spaces, Japanese paths, quotes and trailing separators", RuntimeControlChecks.WindowsArgumentQuoting),
    ("Core.RuntimeControlChecks.TunnelStdioCommandQuoting", "Tunnel stdio command preserves Windows paths through the inner parser", RuntimeControlChecks.TunnelStdioCommandQuoting)
};

(string Id, string Name, Action Run) windowsControl =
    ("WindowsRuntime.ControlPipe", "Current-user control pipe transmits commands and acknowledgements on Windows", RuntimeControlChecks.WindowsPipeTransport);

if (tests.Select(test => test.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tests.Length)
    throw new InvalidOperationException("Duplicate Core test IDs.");
if (args is ["--list"])
{
    foreach (var test in tests)
        Console.WriteLine($"{test.Id}\t{test.Name}");
    return;
}
var selectedTests = tests;
if (args is ["--test-name", var testId])
{
    selectedTests = tests.Append(windowsControl).Where(test => string.Equals(test.Id, testId, StringComparison.Ordinal)).ToArray();
    if (selectedTests.Length != 1)
    {
        Console.WriteLine("Unknown Core test. Use --list.");
        Environment.ExitCode = 2;
        return;
    }
}
else if (args.Length != 0)
{
    Console.WriteLine("Unknown Core test option.");
    Environment.ExitCode = 2;
    return;
}

var failures = 0;
foreach (var test in selectedTests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"TEST-FAIL {test.Id}: {test.Name}");
        TestDiagnostic.Exception(TestDiagnosticLevel.Error, test.Id, exception);
    }
}
Console.WriteLine($"{selectedTests.Length - failures}/{selectedTests.Length} regression tests passed.");
Environment.ExitCode = failures == 0 ? 0 : 1;
}
catch (Exception exception)
{
    // Registry or runner state is unusable: no further check can run here.
    TestDiagnostic.Exception(TestDiagnosticLevel.Critical, "Core registry/run", exception);
    Environment.ExitCode = 1;
}

static void CheckTestDiagnostics()
{
    const string outer = "synthetic outer message\r\nTEST-FAIL Core.Forged: not a result";
    const string inner = "synthetic inner message";
    const string data = "synthetic unlogged Data field";
    using var writer = new StringWriter();
    Exception exception;
    try
    {
        try { throw new ArgumentException(inner); }
        catch (Exception caught) { throw new InvalidOperationException(outer, caught); }
    }
    catch (Exception caught) { exception = caught; }
    exception.Data["private"] = data;
    foreach (var level in new[] { TestDiagnosticLevel.Warning, TestDiagnosticLevel.Error, TestDiagnosticLevel.Critical })
        TestDiagnostic.Exception(level, "test fixture", exception, writer);
    var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    var summaries = lines.Where(line => !line.StartsWith("DEBUG ", StringComparison.Ordinal)).ToArray();
    Equal(6, summaries.Length);
    var levels = new[] { "WARNING", "ERROR", "CRITICAL" };
    for (var i = 0; i < levels.Length; i++)
    {
        Equal(true, summaries[2*i].StartsWith(levels[i] + " test fixture exception: System.InvalidOperationException", StringComparison.Ordinal));
        Equal(true, summaries[2*i+1].StartsWith(levels[i] + " test fixture exception.inner: System.ArgumentException", StringComparison.Ordinal));
        Equal(true, summaries[2*i].Contains("synthetic outer message", StringComparison.Ordinal));
        Equal(true, summaries[2*i+1].Contains(inner, StringComparison.Ordinal));
    }
    Equal(true, summaries.All(line => line.Contains("HRESULT=0x", StringComparison.Ordinal)));
    Equal(true, lines.Any(line => line.StartsWith("DEBUG test fixture exception stack: ", StringComparison.Ordinal) && line.Contains("CheckTestDiagnostics", StringComparison.Ordinal)));
    Equal(true, lines.Any(line => line.StartsWith("DEBUG test fixture exception.inner stack: ", StringComparison.Ordinal) && line.Contains("CheckTestDiagnostics", StringComparison.Ordinal)));
    Equal(false, lines.Any(line => line.StartsWith("TEST-FAIL ", StringComparison.Ordinal)));
    Equal(false, writer.ToString().Contains(data, StringComparison.Ordinal));

    using var aggregateWriter = new StringWriter();
    TestDiagnostic.Exception(TestDiagnosticLevel.Error, "aggregate fixture",
        new AggregateException("outer", new Exception("first"), new Exception("second")), aggregateWriter);
    var aggregateLines = aggregateWriter.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    Equal(true, aggregateLines.Any(line => line.StartsWith("ERROR aggregate fixture exception.inner[0]: ", StringComparison.Ordinal) && line.Contains("first", StringComparison.Ordinal)));
    Equal(true, aggregateLines.Any(line => line.StartsWith("ERROR aggregate fixture exception.inner[1]: ", StringComparison.Ordinal) && line.Contains("second", StringComparison.Ordinal)));
    Equal(true, aggregateLines.Any(line => line.StartsWith("DEBUG aggregate fixture exception.inner[1] stack: <unavailable>", StringComparison.Ordinal)));
    Console.WriteLine("INFORMATION test diagnostic encoding: 日本語の診断ログ");
}

static SendMessageRequest Request(string text = "こんにちは", string? inReplyTo = null) =>
    new(Guid.NewGuid().ToString("D"), text, inReplyTo);

static Subscription SubscriptionFor(string id = "sub_test", DateTimeOffset? expiration = null) =>
    new(id, "https://callback.example.test/events/" + id,
        "whsec_" + Convert.ToBase64String(new byte[32]), expiration ?? DateTimeOffset.UtcNow.AddDays(1));

static void Persistence()
{
    WithDatabase(path =>
    {
        var request = Request();
        ChatMessage reply;
        using (var first = new ChatStore(path))
        {
            first.AddUserMessage(request);
            reply = first.AddReply(request.RequestId, "こんにちは。ご用件をどうぞ。");
        }
        using var reopened = new ChatStore(path);
        Equal(request.Text, reopened.GetRequest(request.RequestId).Text);
        Equal(reply, reopened.ReadMessages().Messages[1]);
        Equal(0, reopened.GetStatus().QueuedCount);
        Throws<ConflictException>(() => new ChatStore(path, "other-channel").Dispose());
    });
}

static void Idempotency()
{
    using var store = new ChatStore(":memory:");
    var request = Request("  改行\nをそのまま残す  ");
    var original = store.AddUserMessage(request);
    Equal(original, store.AddUserMessage(request));
    Equal(original, store.AddUserMessage(request with { RequestId = request.RequestId.ToUpperInvariant() }));
    Throws<ConflictException>(() => store.AddUserMessage(request with { Text = "別の内容" }));
    Throws<ConflictException>(() => store.AddUserMessage(request with { Text = "" }));
    Throws<ConflictException>(() => store.AddUserMessage(request with { InReplyTo = "reply_missing" }));
    Equal(1, store.GetStatus().QueuedCount);
    var reply = store.AddReply(request.RequestId, "返事");
    Equal(reply, store.AddReply(request.RequestId, "返事"));
    Throws<ConflictException>(() => store.AddReply(request.RequestId, "別の返事"));
    Throws<ConflictException>(() => store.AddReply(request.RequestId, ""));
    Equal(2, store.ReadMessages().Messages.Count);
    Equal(original.Id, reply.InReplyTo);
}

static void Validation()
{
    using var store = new ChatStore(":memory:");
    Throws<ValidationException>(() => store.AddUserMessage(Request(" \n\t")));
    Throws<ValidationException>(() => store.AddUserMessage(Request(new string('a', 32769))));
    Throws<ValidationException>(() => store.AddUserMessage(Request() with { RequestId = "invalid" }));
    Throws<ValidationException>(() => store.AddUserMessage(Request() with { RequestId = Guid.Empty.ToString("D") }));
    Throws<ValidationException>(() => store.AddUserMessage(Request(inReplyTo: "reply_missing")));
    Equal(0, store.ReadMessages().Messages.Count);
    Equal(0, store.GetStatus().QueuedCount);
    var request = store.AddUserMessage(Request(new string('a', 32768)));
    Throws<ValidationException>(() => store.AddUserMessage(Request(inReplyTo: request.Id)));
    Throws<KeyNotFoundException>(() => store.AddReply(Guid.NewGuid().ToString("D"), "unknown"));
    Throws<ValidationException>(() => store.AddReply(request.Id, " "));
    Equal(1, store.ReadMessages().Messages.Count);
    Throws<ValidationException>(() => store.ReadMessages(-1));
    Throws<ValidationException>(() => store.ReadMessages(limit: 0));
    Throws<ValidationException>(() => store.ReadMessages(limit: 101));
    Throws<ValidationException>(() => store.GetContext(request.Id, 0));
    Throws<ValidationException>(() => store.SaveSubscription(SubscriptionFor() with { CallbackUrl = "http://example.test" }));
}

static void Pagination()
{
    using var store = new ChatStore(":memory:");
    for (var index = 0; index < 3; index++)
    {
        var request = Request($"質問{index}");
        store.AddUserMessage(request);
        store.AddReply(request.RequestId, $"回答{index}");
    }
    var all = store.ReadMessages();
    var seen = new List<ChatMessage>();
    long cursor = 0;
    MessagePage page;
    do
    {
        page = store.ReadMessages(cursor, 2);
        seen.AddRange(page.Messages);
        True(page.NextCursor > cursor, "A nonempty page advances the cursor.");
        cursor = page.NextCursor;
    } while (page.HasMore);
    True(all.Messages.SequenceEqual(seen), "Paging must preserve order and message identity.");
    var empty = store.ReadMessages(cursor, 2);
    Equal(0, empty.Messages.Count);
    Equal(cursor, empty.NextCursor);
    True(!empty.HasMore, "The exhausted cursor stays exhausted.");
    var next = store.AddUserMessage(Request());
    Equal(next, store.ReadMessages(cursor).Messages.Single());
}

static void DurableRetries()
{
    WithDatabase(path =>
    {
        var now = DateTimeOffset.UtcNow;
        var due = now.AddMinutes(10);
        var request = Request();
        PendingDelivery original;
        using (var first = new ChatStore(path))
        {
            first.SaveSubscription(SubscriptionFor());
            first.AddUserMessage(request);
            original = first.GetNextDelivery(now.AddSeconds(1))!;
            True(original is not null, "The original event is available.");
            first.MarkDeliveryFailed(original!.EventId, "https://secret.example.test/?token=secret", due);
        }
        using var reopened = new ChatStore(path);
        True(reopened.GetNextDelivery(due.AddSeconds(-1)) is null, "A retry must wait for its due time.");
        var retry = reopened.GetNextDelivery(due)!;
        Equal(original.EventId, retry.EventId);
        Equal(original.Message, retry.Message);
        Equal(1, retry.Attempts);
        True(!reopened.GetStatus().LastError!.Contains("secret", StringComparison.Ordinal), "Errors must not expose URLs or secrets.");
        reopened.MarkDelivered(retry.EventId);
        Equal(1, reopened.GetStatus().AwaitingReplyCount);
        Equal(0, reopened.GetStatus().QueuedCount);
        True(reopened.GetNextDelivery(due) is null, "Acknowledged events wait for a reply without redelivery.");
    });
}

static void QueuedBeforeSubscription()
{
    using var store = new ChatStore(":memory:");
    var first = store.AddUserMessage(Request("first"));
    var second = store.AddUserMessage(Request("second"));
    True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "An unbound message cannot be sent.");
    Equal(2, store.GetStatus().QueuedCount);
    store.SaveSubscription(SubscriptionFor());
    var delivery = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    Equal(first.Id, delivery.Message.Id);
    store.MarkDelivered(delivery.EventId);
    Equal(second.Id, store.GetNextDelivery(DateTimeOffset.UtcNow)!.Message.Id);
}

static void ExpiredSubscription()
{
    WithDatabase(path =>
    {
        var expired = SubscriptionFor(expiration: DateTimeOffset.UtcNow.AddSeconds(-1));
        using (var first = new ChatStore(path))
        {
            first.SaveSubscription(expired);
            first.AddUserMessage(Request());
            True(!first.GetStatus().Subscribed, "An expired subscription is disconnected.");
            True(first.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Expiry stops delivery.");
            first.SaveSubscription(expired with { RefreshBefore = DateTimeOffset.UtcNow.AddDays(1) });
            True(first.GetNextDelivery(DateTimeOffset.UtcNow) is not null, "A verified renewal resumes delivery.");
            first.Unsubscribe("unrelated");
            True(first.GetStatus().Subscribed, "Unsubscribing an unknown ID is idempotent.");
            first.Unsubscribe(expired.Id);
        }
        using var reopened = new ChatStore(path);
        True(reopened.GetSubscription() is null, "Unsubscription persists.");
        True(reopened.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Revocation stops delivery after restart.");
        Equal(0, reopened.RetryFailedDeliveries());
    });
}

static void SubscriptionBinding()
{
    using var store = new ChatStore(":memory:");
    var subscription = SubscriptionFor();
    store.SaveSubscription(subscription);
    var request = store.AddUserMessage(Request());
    var delivery = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    store.MarkDelivered(delivery.EventId);
    Throws<ConflictException>(() => store.SaveSubscription(SubscriptionFor("other")));
    Throws<ConflictException>(() => store.SaveSubscription(subscription with { CallbackUrl = "https://other.example.test/" }));
    store.Unsubscribe(subscription.Id);
    Throws<ConflictException>(() => store.SaveSubscription(SubscriptionFor("other")));
    store.SaveSubscription(subscription with { Secret = "rotated-secret" });
    Equal("rotated-secret", store.GetSubscription()!.Secret);
    store.AddReply(request.Id, "done");
    store.SaveSubscription(SubscriptionFor("other"));
    var next = store.AddUserMessage(Request());
    var nextDelivery = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    Equal("other", nextDelivery.Subscription.Id);
    Equal(next.Id, nextDelivery.Message.Id);
}

static void ReplyBeforeReceipt()
{
    using var store = new ChatStore(":memory:");
    store.SaveSubscription(SubscriptionFor());
    var request = store.AddUserMessage(Request());
    var delivery = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    var reply = store.AddReply(request.Id, "finished before callback acknowledgement");
    store.MarkDeliveryFailed(delivery.EventId, "timeout", DateTimeOffset.UtcNow);
    True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "A final answer stops retrying its event.");
    store.MarkDelivered(delivery.EventId);
    store.MarkDeliveryFailed(delivery.EventId, "late timeout", DateTimeOffset.UtcNow);
    Equal(0, store.GetStatus().QueuedCount);
    Equal(0, store.GetStatus().AwaitingReplyCount);
    Equal<string?>(null, store.GetStatus().LastError);
    Equal(reply, store.ReadMessages().Messages.Last());
}

static void ContextSnapshot()
{
    using var store = new ChatStore(":memory:");
    var first = store.AddUserMessage(Request("question 1"));
    var firstReply = store.AddReply(first.Id, "answer 1");
    var second = store.AddUserMessage(Request("question 2", firstReply.Id));
    store.AddReply(second.Id, "later answer");
    store.AddUserMessage(Request("future question"));
    var context = store.GetContext(second.Id);
    Equal(3, context.Count);
    Equal(second, context.Last());
    True(context.All(message => message.Sequence <= second.Sequence), "Future messages cannot enter old events.");
    Equal(firstReply, store.GetContext(second.Id, 2)[0]);
}

static void ManualRetries()
{
    using var store = new ChatStore(":memory:");
    var subscription = SubscriptionFor();
    store.SaveSubscription(subscription);
    var requests = Enumerable.Range(0, 3).Select(index => store.AddUserMessage(Request($"retry {index}"))).ToList();
    store.MarkDeliveryFailed("evt_" + requests[0].Id, "timeout", DateTimeOffset.MaxValue);
    store.MarkDeliveryFailed("evt_" + requests[1].Id, "callback_expired", DateTimeOffset.MaxValue);
    store.MarkDeliveryFailed("evt_" + requests[2].Id, "payload_too_large", DateTimeOffset.MaxValue);
    Equal(1, store.RetryFailedDeliveries());
    var transient = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    Equal(requests[0].Id, transient.Message.Id);
    Equal(0, transient.Attempts);
    store.MarkDelivered(transient.EventId);
    True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Manual retry preserves terminal failures.");
    store.SaveSubscription(subscription with { RefreshBefore = DateTimeOffset.UtcNow.AddDays(2) });
    var renewed = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    Equal(requests[1].Id, renewed.Message.Id);
    store.MarkDelivered(renewed.EventId);
    True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Oversized payloads stay suspended after renewal.");
}

static void ConcurrentRetries()
{
    using var store = new ChatStore(":memory:");
    var request = Request();
    Parallel.For(0, 12, _ => store.AddUserMessage(request));
    Parallel.For(0, 12, _ => store.AddReply(request.RequestId, "one answer"));
    Equal(2, store.ReadMessages().Messages.Count);
    Equal(0, store.GetStatus().QueuedCount);
}

static void LateFailureAfterManualRetry()
{
    WithDatabase(path =>
    {
        PendingDelivery oldAttempt;
        using (var store = new ChatStore(path))
        {
            store.SaveSubscription(SubscriptionFor());
            store.AddUserMessage(Request());
            var firstAttempt = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            store.MarkDeliveryFailed(firstAttempt.EventId, "timeout", DateTimeOffset.UtcNow,
                firstAttempt.Generation);
            oldAttempt = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            Equal(1, oldAttempt.Attempts);

            Equal(1, store.RetryFailedDeliveries());
            store.MarkDeliveryFailed(oldAttempt.EventId, "timeout", DateTimeOffset.MaxValue,
                oldAttempt.Generation);
            var current = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            True(current is not null, "A late failure cannot suspend a manually reset delivery.");
            Equal(oldAttempt.Generation + 1, current!.Generation);
            Equal(0, current.Attempts);
            Equal<string?>(null, store.GetStatus().LastError);
        }

        using var reopened = new ChatStore(path);
        reopened.MarkDeliveryFailed(oldAttempt.EventId, "timeout", DateTimeOffset.MaxValue,
            oldAttempt.Generation);
        var pending = reopened.GetNextDelivery(DateTimeOffset.UtcNow)!;
        True(pending is not null, "The generation fence survives a restart.");
        Equal(oldAttempt.Generation + 1, pending!.Generation);
        Equal(0, pending.Attempts);
    });
}

static void LateFailureAfterRenewal()
{
    using var store = new ChatStore(":memory:");
    var subscription = SubscriptionFor();
    store.SaveSubscription(subscription);
    var first = store.AddUserMessage(Request("already in flight"));
    var oldAttempt = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    var second = store.AddUserMessage(Request("previously expired"));
    store.MarkDeliveryFailed("evt_" + second.Id, "callback_expired", DateTimeOffset.MaxValue, 0);

    store.SaveSubscription(subscription with
    {
        Secret = "renewed-key",
        RefreshBefore = DateTimeOffset.UtcNow.AddDays(2)
    });
    store.MarkDeliveryFailed(oldAttempt.EventId, "callback_expired", DateTimeOffset.MaxValue,
        oldAttempt.Generation);
    var current = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    True(current is not null, "A 410 response using the old key cannot suspend the renewed delivery.");
    Equal(first.Id, current!.Message.Id);
    Equal(oldAttempt.Generation + 1, current.Generation);
    Equal("renewed-key", current.Subscription.Secret);
    Equal(0, current.Attempts);
    Equal<string?>(null, store.GetStatus().LastError);

    // An acknowledgement still confirms the same immutable event even when it
    // belongs to an attempt that began before the connection was renewed.
    store.MarkDelivered(oldAttempt.EventId);
    Equal(1, store.GetStatus().AwaitingReplyCount);
    var resumed = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
    Equal(second.Id, resumed.Message.Id);
    Equal(1, resumed.Generation);
    Equal(0, resumed.Attempts);
    store.MarkDeliveryFailed(resumed.EventId, "callback_expired", DateTimeOffset.MaxValue, 0);
    Equal(resumed.EventId, store.GetNextDelivery(DateTimeOffset.UtcNow)!.EventId);
}

static void ThreadMembershipPersistence()
{
    var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
    var legacy = Request("legacy");
    var root = Request("first topic") with { Thread = new ThreadDestination(true, null) };
    var second = Request("second topic") with { Thread = new ThreadDestination(true, null) };
    string id;
    string secondId;
    try
    {
        using (var store = new ChatStore(path))
        {
            True(store.AddUserMessage(legacy).Thread is null, "Legacy send became threaded");
            var first = store.AddUserMessage(root);
            id = first.Thread?.ThreadId ?? throw new InvalidOperationException("No thread on root");
            secondId = store.AddUserMessage(second).Thread?.ThreadId ?? throw new InvalidOperationException("No second thread");
            True(id != secondId && first.Thread?.Position == 1, "Root identity or position is incorrect");
            True(store.AddUserMessage(root) == first, "Repeating the root created a different assignment");
            Throws<ConflictException>(() => store.AddUserMessage(root with { Thread = new ThreadDestination(false, secondId) }));
            var drafts = new HagoromoChan.Desktop.ConversationDrafts();
            drafts.Observe(id); // The old passive candidate path does not select a destination.
            True(drafts.Destination.StartNew, "A passive offer should not implicitly redirect a new draft");
            drafts.Observe(id, explicitOpen: true); // Shared by manual entry and local send acceptance.
            var followup = Request("continued") with { Thread = drafts.Destination };
            var storedFollowup = store.AddUserMessage(followup);
            True(storedFollowup.Thread == new ThreadMembership(id, 2),
                "A second send before the first reply must be stored in the accepted thread, not create a new one");
            var response = store.AddReply(root.RequestId, "answer");
            True(response.InReplyTo == root.RequestId && response.Thread == new ThreadMembership(id, 3), "Reply pair and membership did not both persist");
            True(store.AddReply(root.RequestId, "answer") == response, "Repeating the answer allocated another position");
            Throws<ValidationException>(() => store.AddUserMessage(Request("unknown") with
                { Thread = new ThreadDestination(false, Guid.NewGuid().ToString("D")) }));
            var proactiveId = Guid.NewGuid().ToString("D");
            var proactive = store.AddProactiveMessage(proactiveId, "proactive", new ThreadDestination(false, secondId));
            True(proactive.InReplyTo is null && proactive.Thread == new ThreadMembership(secondId, 2),
                "Proactive membership created a reply pair or used the wrong thread");
            True(store.AddProactiveMessage(proactiveId, "proactive", new ThreadDestination(false, secondId)) == proactive,
                "Proactive retry duplicated the message or membership");
            True(store.ReadMessages().Messages.Count == 6, "Rejected destination or retry added an extra message");
        }
        using (var legacySchema = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            legacySchema.Open();
            using var command = legacySchema.CreateCommand();
            command.CommandText = """
                DROP TABLE message_reply_titles;
                DROP TABLE message_thread_moves;
                DROP TABLE message_thread_positions;
                DROP VIEW messages_with_threads;
                CREATE VIEW messages_with_threads AS
                    SELECT m.*, t.thread_id, t.thread_position FROM messages m
                    LEFT JOIN message_thread_members t ON t.message_id = m.id;
                PRAGMA user_version = 3;
                """;
            command.ExecuteNonQuery();
        }
        var rename = Request("rename") with { Thread = new ThreadDestination(false, id) };
        using (var store = new ChatStore(path))
        {
            True(store.GetRequest(root.RequestId).Thread == new ThreadMembership(id, 1), "Membership was not restored");
            Equal("first topic", store.GetRequest(root.RequestId).ThreadTitle);
            True(store.GetRequest(second.RequestId).Thread == new ThreadMembership(secondId, 1), "Second thread was not restored");
            True(store.GetContext(root.RequestId)[^1].Thread?.ThreadId == id, "Context lost membership");
            True(store.GetRequest(legacy.RequestId).Thread is null, "Reopen changed legacy membership");
            store.AddUserMessage(rename);
            store.AddReply(rename.RequestId, "renamed", "保存後の題名");
        }
        using (var store = new ChatStore(path))
        {
            Equal("保存後の題名", store.GetRequest(root.RequestId).ThreadTitle);
            Equal("second topic", store.GetRequest(second.RequestId).ThreadTitle);
            Equal(8, store.ReadMessages().Messages.Count);
            Equal(rename.RequestId, store.AddReply(rename.RequestId, "renamed", "保存後の題名").InReplyTo);
            Throws<ConflictException>(() => store.AddReply(rename.RequestId, "renamed", "different title"));
            Equal(8, store.ReadMessages().Messages.Count);
        }
    }
    finally
    {
        File.Delete(path);
    }
}

static void ThreadMovement()
{
    WithDatabase(path =>
    {
        var start = new ThreadDestination(true, null);
        var request = Request("real message identity") with { Thread = start };
        var op = Guid.NewGuid().ToString("D");
        var op2 = Guid.NewGuid().ToString("D");
        var looseOp = Guid.NewGuid().ToString("D");
        ChatMessage original;
        ChatMessage reply;
        ChatMessage legacy;
        string a, b;
        long historyCursor;
        using (var store = new ChatStore(path))
        {
            original = store.AddUserMessage(request);
            a = original.Thread!.ThreadId;
            b = store.AddUserMessage(Request("second") with { Thread = start }).Thread!.ThreadId;
            reply = store.AddReply(request.RequestId, "the answer");
            legacy = store.AddProactiveMessage(Guid.NewGuid().ToString("D"), "unthreaded");
            historyCursor = store.ReadMessages().NextCursor;
            Equal(0, store.ReadThreadChanges().Changes.Count);
            var moved = store.MoveMessageToThread(op, original.Id, b);
            Equal(new ThreadMembership(b, 2), moved.Thread);
            Equal(moved, store.MoveMessageToThread(op, original.Id, b));
            Throws<ConflictException>(() => store.MoveMessageToThread(op, reply.Id, b));
            Throws<KeyNotFoundException>(() => store.MoveMessageToThread(op2, "partial ID", b));
            Throws<ValidationException>(() => store.MoveMessageToThread(op2, original.Id, Guid.NewGuid().ToString("D")));
            Equal(1, store.ReadThreadChanges().Changes.Count);
            Equal(0, store.ReadMessages(historyCursor).Messages.Count);
        }
        using (var store = new ChatStore(path))
        {
            var moved = store.MoveMessageToThread(op2, original.Id, a);
            Equal(new ThreadMembership(a, 3), moved.Thread);
            var loose = store.MoveMessageToThread(looseOp, legacy.Id, b);
            Equal(new ThreadMembership(b, 3), loose.Thread);
            Equal(new ThreadMembership(b, 2), store.MoveMessageToThread(op, original.Id, b).Thread);
            Equal(new ThreadMembership(a, 3), store.GetRequest(original.Id).Thread);
            Equal(new OriginalThreadMembership(original.Thread), store.GetRequest(original.Id).OriginalThread);
            Equal(reply, store.AddReply(original.Id, "the answer"));
            Equal(original.Sequence, store.GetRequest(original.Id).Sequence);
            Equal(original.CreatedAt, store.GetRequest(original.Id).CreatedAt);
            Equal(original.Text, store.GetRequest(original.Id).Text);
            Equal(original.InReplyTo, store.GetRequest(original.Id).InReplyTo);
            var page = store.ReadThreadChanges(0, 2);
            True(page.HasMore, "Expected more than one change page.");
            True(page.Changes.All(c => c.Thread == moved.Thread), "Sync uses the current authoritative membership.");
            var last = store.ReadThreadChanges(page.NextCursor, 2);
            True(!last.HasMore && last.Changes.Count == 1, "Change cursor repeated or skipped a record.");
            Equal(new OriginalThreadMembership(null), last.Changes.Single().OriginalThread);
            Equal(0, store.ReadThreadChanges(last.NextCursor).Changes.Count);
            Equal(0, store.ReadMessages(historyCursor).Messages.Count);
            Equal(4, store.ReadMessages().Messages.Count);
        }
    });
}

static void GenerationMigration()
{
    WithDatabase(path =>
    {
        var due = DateTimeOffset.UtcNow.AddMinutes(5);
        PendingDelivery original;
        using (var store = new ChatStore(path))
        {
            store.SaveSubscription(SubscriptionFor());
            store.AddUserMessage(Request("survives migration"));
            original = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            store.MarkDeliveryFailed(original.EventId, "timeout", due);
        }

        // Recreate the prior schema without the generation column while leaving
        // real saved messages, subscription and retry state in place.
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "ALTER TABLE outbox DROP COLUMN generation; PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
        }

        using var upgraded = new ChatStore(path);
        True(upgraded.GetNextDelivery(due.AddSeconds(-1)) is null, "Migration preserves retry timing.");
        var pending = upgraded.GetNextDelivery(due)!;
        Equal(original.EventId, pending.EventId);
        Equal(original.Message, pending.Message);
        Equal(1, pending.Attempts);
        Equal(0, pending.Generation);
        Equal(1, upgraded.RetryFailedDeliveries());
        Equal(1, upgraded.GetNextDelivery(DateTimeOffset.UtcNow)!.Generation);
    });
}

static void WithDatabase(Action<string> test)
{
    var directory = Path.Combine(Path.GetTempPath(), "hagoromo-regression", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        test(Path.Combine(directory, "messages.db"));
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }
}

static void True(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; received {actual}.");
}

static void Throws<T>(Action action) where T : Exception
{
    try
    {
        action();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
