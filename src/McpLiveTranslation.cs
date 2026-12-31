using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameTranslateToolkit;

public sealed partial class TranslationService
{
    public const string McpLiveProviderId = "mcp-live";
    public const string McpLiveProviderName = "MCP 外部助手（实时）";
    public const string McpLiveModelName = "MCP Agent";
    public const int McpLiveMaxBatchLines = 30;
    public const int McpLiveDefaultBatchLines = 12;
    public const int McpLiveMaxWaitSeconds = 25;
    public const int McpLiveDefaultWaitSeconds = 20;

    private static readonly TimeSpan McpLiveRequestTimeout = TimeSpan.FromSeconds(55);
    private static readonly TimeSpan McpLiveTestTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan McpLiveLeaseDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan McpLiveListenerTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan McpLiveCoalesceWindow = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan McpLiveRecentLeaseTtl = TimeSpan.FromMinutes(3);

    private readonly object _liveLock = new();
    private readonly List<LiveWorkItem> _liveItems = [];
    private readonly Dictionary<string, LiveRecentLease> _liveRecentLeases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _liveListeners = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _liveStop = new();
    private TaskCompletionSource _liveSignal = NewSignal();
    private long _liveCompletedTotal;

    public static bool IsMcpLiveProvider(string? providerId)
        => string.Equals(providerId?.Trim(), McpLiveProviderId, StringComparison.Ordinal);

    private static ProviderRecord CreateMcpLiveProviderRecord() => new()
    {
        Id = McpLiveProviderId,
        Name = McpLiveProviderName,
        BaseUrl = "http://127.0.0.1",
        Model = McpLiveModelName,
        TimeoutSeconds = 55,
        Revision = 1
    };

    public void StopMcpLive()
    {
        try { _liveStop.Cancel(); } catch { }
        List<LiveWorkItem> pending;
        lock (_liveLock)
        {
            pending = [.. _liveItems];
            _liveItems.Clear();
            _liveRecentLeases.Clear();
            _liveSignal.TrySetResult();
        }
        foreach (var item in pending)
            item.TrySetCanceledAll();
    }

    public object LiveMcpStatus()
    {
        var data = _store.Snapshot();
        var selectedGlobally = IsMcpLiveProvider(data.Settings.ProviderId);
        var gamesUsingMcp = data.Games.Count(g => g.Enabled && (IsMcpLiveProvider(g.ProviderId)
            || (string.IsNullOrWhiteSpace(g.ProviderId) && selectedGlobally)));

        var now = DateTimeOffset.UtcNow;
        lock (_liveLock)
        {
            SweepLiveStateLocked(now);
            var activeListeners = _liveListeners.Count;
            DateTimeOffset? lastSeen = activeListeners > 0 ? _liveListeners.Values.Max() : null;
            var queued = _liveItems.Count(i => i.LeaseId == null);
            var leased = _liveItems.Count(i => i.LeaseId != null);
            return new
            {
                providerId = McpLiveProviderId,
                providerName = McpLiveProviderName,
                enabled = data.Settings.Enabled,
                selectedGlobally,
                gamesUsingMcp,
                listenerConnected = activeListeners > 0,
                activeListeners,
                lastSeenAt = lastSeen,
                queued,
                leased,
                completedTotal = _liveCompletedTotal
            };
        }
    }

    private async Task<TranslationResult> ExecuteMcpLiveAsync(RequestContext context, CancellationToken ct, bool background = false)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var watch = Stopwatch.StartNew();
        LiveWorkItem? workItem = null;
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var countedInFlight = false;
        try
        {
            if (!context.Test)
            {
                var latest = _store.Snapshot();
                if (!latest.Settings.Enabled || latest.Games.Any(g => g.Id == context.GameId && !g.Enabled))
                    throw new InvalidOperationException("翻译已暂停。");
            }

            var data = _store.Snapshot();
            var gameName = context.GameId is null ? "" : data.Games.FirstOrDefault(g => g.Id == context.GameId)?.Name ?? "";
            var now = DateTimeOffset.UtcNow;
            bool hasListener;
            bool joinedExisting = false;
            lock (_liveLock)
            {
                if (_liveStop.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
                SweepLiveStateLocked(now);
                hasListener = _liveListeners.Count > 0;
                if (!context.Test)
                {
                    workItem = _liveItems.FirstOrDefault(i => !i.Test && string.Equals(i.CacheKey, context.CacheKey, StringComparison.Ordinal));
                }
                if (workItem != null)
                {
                    joinedExisting = true;
                    if (!background) workItem.Background = false;
                    workItem.Waiters.Add(waiter);
                }
                else
                {
                    if (_liveItems.Count >= MaxPending)
                        throw new InvalidOperationException("MCP 实时翻译队列已满，请确认外部助手正在监听并及时回传。");
                    workItem = new LiveWorkItem(
                        Id: "L" + Guid.NewGuid().ToString("N")[..15],
                        RequestId: requestId,
                        GameId: context.GameId,
                        GameName: gameName,
                        Source: context.Input.Text,
                        From: context.From,
                        To: context.To,
                        Prompt: context.Prompt,
                        Context: context.Context,
                        Glossary: context.Glossary,
                        CacheKey: context.CacheKey,
                        Persist: context.Persist,
                        Test: context.Test,
                        Background: background,
                        ProtectedTokens: ExtractProtectedTokens(context.Input.Text),
                        EnqueuedAt: now);
                    workItem.Waiters.Add(waiter);
                    _liveItems.Add(workItem);
                    SignalLiveQueueLocked();
                }
            }

            ChangeStats(s => s.InFlight++);
            countedInFlight = true;
            _logs.Write("Info", "translation", context.Test ? "等待 MCP 外部助手响应试译" : joinedExisting ? "合并到已排队的 MCP 实时翻译项" : "等待 MCP 外部助手实时翻译",
                context.GameId, requestId, new { itemId = workItem.Id, characters = workItem.Source.Length, listenerConnected = hasListener, joinedExisting });

            var waitLimit = context.Test ? McpLiveTestTimeout : McpLiveRequestTimeout;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _liveStop.Token);
            linked.CancelAfter(waitLimit);

            string translated;
            try
            {
                translated = await waiter.Task.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_liveStop.IsCancellationRequested)
            {
                throw new InvalidOperationException(hasListener
                    ? "等待 MCP 外部助手回传译文超时；请检查助手是否仍在运行。"
                    : "未检测到活跃的 MCP 外部助手监听；请在助手中开启梨花实时翻译监听后再试。");
            }

            var elapsed = watch.ElapsedMilliseconds;
            ChangeStats(s => { s.Completed++; s.LastElapsedMs = elapsed; });
            _logs.Write("Info", "translation", context.Test ? "MCP 外部助手试译成功" : "MCP 实时翻译完成",
                context.GameId, requestId, new { itemId = workItem.Id, elapsedMs = elapsed });
            return new TranslationResult
            {
                Text = translated,
                Cached = false,
                RequestId = requestId,
                ElapsedMs = elapsed
            };
        }
        catch (OperationCanceledException)
        {
            ChangeStats(s => s.Failed++);
            _logs.Write("Debug", "translation", "MCP 实时翻译请求已取消", context.GameId, requestId);
            throw;
        }
        catch (Exception ex)
        {
            ChangeStats(s => s.Failed++);
            var safe = ex is InvalidOperationException ? ex.Message : "MCP 实时翻译处理失败。";
            _logs.Write("Warning", "translation", safe, context.GameId, requestId);
            throw new InvalidOperationException(safe);
        }
        finally
        {
            if (workItem != null)
            {
                lock (_liveLock)
                {
                    workItem.Waiters.Remove(waiter);
                    if (workItem.Waiters.Count == 0 && workItem.LeaseId == null)
                    {
                        _liveItems.Remove(workItem);
                    }
                }
            }
            if (countedInFlight) ChangeStats(s => s.InFlight--);
        }
    }

    public async Task<object> WaitLiveBatchAsync(string clientId, int? waitSeconds, int? maxLines, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
            throw new ArgumentException("Invalid clientId.");
        var waitSec = Math.Clamp(waitSeconds ?? McpLiveDefaultWaitSeconds, 1, McpLiveMaxWaitSeconds);
        var limit = Math.Clamp(maxLines ?? McpLiveDefaultBatchLines, 1, McpLiveMaxBatchLines);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(waitSec);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _liveStop.Token);
        while (true)
        {
            linked.Token.ThrowIfCancellationRequested();
            Task signalTask;
            DateTimeOffset? firstUnleasedAt = null;
            List<LiveWorkItem>? existingClientBatch = null;
            string? existingLeaseId = null;

            lock (_liveLock)
            {
                var now = DateTimeOffset.UtcNow;
                _liveListeners[clientId] = now;
                SweepLiveStateLocked(now);

                var held = _liveItems.Where(i => i.LeaseId != null && i.ClientId == clientId).ToList();
                if (held.Count > 0)
                {
                    existingLeaseId = held[0].LeaseId!;
                    var expires = now.Add(McpLiveLeaseDuration);
                    foreach (var item in held) item.LeaseExpiresAt = expires;
                    if (_liveRecentLeases.TryGetValue(existingLeaseId, out var recent))
                        recent.ExpiresAt = now.Add(McpLiveRecentLeaseTtl);
                    existingClientBatch = held;
                }
                else
                {
                    var unleased = _liveItems.Where(i => i.LeaseId == null).ToList();
                    if (unleased.Count > 0)
                    {
                        firstUnleasedAt = unleased.Min(i => i.EnqueuedAt);
                    }
                }
                signalTask = _liveSignal.Task;
            }

            if (existingClientBatch != null && existingLeaseId != null)
            {
                return BuildLiveBatchPayload(existingLeaseId, existingClientBatch);
            }

            if (firstUnleasedAt is { } oldest)
            {
                var age = DateTimeOffset.UtcNow - oldest;
                if (age < McpLiveCoalesceWindow && limit > 1)
                {
                    var delay = McpLiveCoalesceWindow - age;
                    if (delay > TimeSpan.FromMilliseconds(5))
                    {
                        try { await Task.Delay(delay, linked.Token); }
                        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested) { throw; }
                    }
                }

                List<LiveWorkItem>? claimed = null;
                string? leaseId = null;
                List<(LiveWorkItem Item, string CachedText)>? satisfiedFromCache = null;
                var cacheSnapshot = _store.Snapshot();
                lock (_liveLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    _liveListeners[clientId] = now;
                    SweepLiveStateLocked(now);
                    // Fulfill any unleased non-test item that already landed in cache from an earlier lease.
                    foreach (var item in _liveItems.Where(i => i.LeaseId == null && !i.Test).ToList())
                    {
                        var hit = cacheSnapshot.Translations.FirstOrDefault(t => !t.Manual && t.CacheKey == item.CacheKey);
                        if (hit != null)
                        {
                            _liveItems.Remove(item);
                            satisfiedFromCache ??= [];
                            satisfiedFromCache.Add((item, hit.Translation));
                        }
                    }
                    var candidates = _liveItems
                        .Where(i => i.LeaseId == null)
                        .OrderBy(i => i.Background ? 1 : 0)
                        .ThenBy(i => i.EnqueuedAt)
                        .ToList();
                    if (candidates.Count > 0)
                    {
                        var head = candidates[0];
                        claimed = [];
                        var totalChars = 0;
                        foreach (var item in candidates)
                        {
                            if (claimed.Count >= limit) break;
                            if (!SameGame(item.GameId, head.GameId)
                                || !SameLanguage(item.From, head.From)
                                || !SameLanguage(item.To, head.To))
                                continue;
                            if (claimed.Count > 0 && totalChars + item.Source.Length > PrefetchCharacters)
                                continue;
                            claimed.Add(item);
                            totalChars += item.Source.Length;
                        }
                        leaseId = Guid.NewGuid().ToString("N");
                        var expires = now.Add(McpLiveLeaseDuration);
                        foreach (var item in claimed)
                        {
                            item.LeaseId = leaseId;
                            item.ClientId = clientId;
                            item.LeaseExpiresAt = expires;
                        }
                        _liveRecentLeases[leaseId] = new LiveRecentLease(
                            leaseId,
                            clientId,
                            now.Add(McpLiveRecentLeaseTtl),
                            claimed.Select(LiveSnapshotItem.FromWork).ToDictionary(s => s.Id, StringComparer.Ordinal));
                    }
                }

                if (satisfiedFromCache != null)
                {
                    foreach (var (item, text) in satisfiedFromCache)
                        item.TrySetResultAll(text);
                }

                if (claimed is { Count: > 0 } && leaseId != null)
                {
                    return BuildLiveBatchPayload(leaseId, claimed);
                }
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                var data = _store.Snapshot();
                var selectedGlobally = IsMcpLiveProvider(data.Settings.ProviderId);
                var gamesUsingMcp = data.Games.Count(g => g.Enabled && (IsMcpLiveProvider(g.ProviderId)
                    || (string.IsNullOrWhiteSpace(g.ProviderId) && selectedGlobally)));
                lock (_liveLock) { _liveListeners[clientId] = DateTimeOffset.UtcNow; }
                return new
                {
                    status = "idle",
                    enabled = data.Settings.Enabled,
                    selectedGlobally,
                    gamesUsingMcp,
                    message = !data.Settings.Enabled
                        ? "梨花全局翻译当前已暂停；若用户仍在准备游戏，可稍后继续等待或询问用户。"
                        : !selectedGlobally && gamesUsingMcp == 0
                            ? "当前暂无待译文本（提醒：梨花尚未将全局或游戏翻译服务切换为“MCP 外部助手（实时）”）。"
                            : "当前暂无新的实时待译文本；若用户仍在游玩，请立即继续调用 rika_wait_live 等待下一句。"
                };
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            var sleepTask = Task.Delay(remaining, delayCts.Token);
            var completed = await Task.WhenAny(signalTask, sleepTask);
            delayCts.Cancel();
            if (completed == sleepTask && linked.Token.IsCancellationRequested)
                linked.Token.ThrowIfCancellationRequested();
        }
    }

    public async Task<object> SubmitLiveBatchAsync(string clientId, string leaseId, JsonElement translations, JsonElement? terms = null)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
            throw new ArgumentException("Invalid clientId.");
        if (string.IsNullOrWhiteSpace(leaseId) || !Regex.IsMatch(leaseId, "\\A[a-f0-9]{32}\\z"))
            throw new ArgumentException("Invalid leaseId.");
        if (translations.ValueKind != JsonValueKind.Array || translations.GetArrayLength() is < 1 or > McpLiveMaxBatchLines)
            throw new ArgumentException($"translations 需包含 1–{McpLiveMaxBatchLines} 条译文。");

        var submitted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in translations.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("translations 条目格式无效。");
            var id = row.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
            var text = row.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String ? textProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || text is null)
                throw new ArgumentException("每条译文都必须包含有效的 id 和 text。");
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException($"条目 {id} 的译文不能为空。");
            submitted[id] = text;
        }

        List<LiveWorkItem> activeLeaseItems;
        LiveRecentLease? recentLease;
        lock (_liveLock)
        {
            var now = DateTimeOffset.UtcNow;
            _liveListeners[clientId] = now;
            SweepLiveStateLocked(now);
            activeLeaseItems = _liveItems.Where(i => i.LeaseId == leaseId).ToList();
            _liveRecentLeases.TryGetValue(leaseId, out recentLease);
            if (activeLeaseItems.Count == 0 && recentLease == null)
                throw new InvalidOperationException("该实时批次不存在或已过期，请重新调用 rika_wait_live 获取最新待译文本。");
            var owner = activeLeaseItems.FirstOrDefault()?.ClientId ?? recentLease?.ClientId;
            if (owner != null && !string.Equals(owner, clientId, StringComparison.Ordinal))
                throw new InvalidOperationException("该实时批次已由其他连接持有。");
        }

        // Build lookup across active waiters + recent snapshot (so late submissions still populate cache!)
        var targetLookup = new Dictionary<string, LiveSnapshotItem>(StringComparer.Ordinal);
        if (recentLease != null)
        {
            foreach (var kv in recentLease.Items) targetLookup[kv.Key] = kv.Value;
        }
        foreach (var active in activeLeaseItems)
        {
            targetLookup[active.Id] = LiveSnapshotItem.FromWork(active);
        }

        foreach (var id in submitted.Keys)
        {
            if (!targetLookup.ContainsKey(id))
                throw new InvalidOperationException($"条目 {id} 不属于当前批次 {leaseId}。");
        }

        var accepted = new List<(LiveSnapshotItem Meta, string Validated)>();
        var errors = new List<string>();

        foreach (var (id, rawText) in submitted)
        {
            var meta = targetLookup[id];
            try
            {
                var cleaned = ValidateManualTranslation(meta.Source, rawText);
                accepted.Add((meta, cleaned));
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"{id}: {ex.Message}");
            }
        }

        // Persist valid non-test items immediately so game UI updates right away even if 1 sibling line needs a retry!
        var toPersist = accepted.Where(a => a.Meta.Persist && !a.Meta.Test).ToList();
        if (toPersist.Count > 0)
        {
            await _store.UpdateAsync(data =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var (meta, text) in toPersist)
                {
                    var existing = data.Translations.FirstOrDefault(t => !t.Manual && t.CacheKey == meta.CacheKey);
                    if (existing is null)
                    {
                        data.Translations.Add(new TranslationRecord
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            GameId = meta.GameId,
                            Source = meta.Source,
                            Translation = text,
                            From = meta.From,
                            To = meta.To,
                            ProviderId = McpLiveProviderId,
                            Model = McpLiveModelName,
                            CacheKey = meta.CacheKey,
                            Manual = false,
                            CreatedAt = now,
                            UpdatedAt = now
                        });
                    }
                    else
                    {
                        existing.Translation = text;
                        existing.UpdatedAt = now;
                    }
                }
            });
        }

        var glossaryAdded = 0;
        if (terms is { ValueKind: JsonValueKind.Array } termsArray && termsArray.GetArrayLength() > 0 && accepted.Count > 0)
        {
            var gameId = accepted.Select(a => a.Meta.GameId).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g));
            if (!string.IsNullOrWhiteSpace(gameId) && _store.Snapshot().Settings.GlossaryAutoExtract)
            {
                var pairs = accepted.Select(a => new AutoGlossaryPair(a.Meta.Source, a.Validated)).ToList();
                glossaryAdded = await SaveMcpExtractedTermsAsync(gameId!, termsArray, pairs);
            }
        }

        int remainingOnLease;
        int remainingQueued;
        var missingIds = new List<string>();
        var toComplete = new List<(LiveWorkItem Item, string Text)>();
        lock (_liveLock)
        {
            var now = DateTimeOffset.UtcNow;
            var acceptedMap = accepted.ToDictionary(a => a.Meta.Id, a => a.Validated, StringComparer.Ordinal);
            var acceptedByCacheKey = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var a in accepted)
            {
                if (!a.Meta.Test && !string.IsNullOrEmpty(a.Meta.CacheKey))
                    acceptedByCacheKey[a.Meta.CacheKey] = a.Validated;
            }
            foreach (var active in _liveItems.Where(i => i.LeaseId == leaseId).ToList())
            {
                if (acceptedMap.TryGetValue(active.Id, out var doneText))
                {
                    _liveItems.Remove(active);
                    _liveCompletedTotal++;
                    toComplete.Add((active, doneText));
                }
                else
                {
                    active.LeaseExpiresAt = now.Add(McpLiveLeaseDuration);
                    if (!submitted.ContainsKey(active.Id))
                        missingIds.Add(active.Id);
                }
            }
            // Complete any other queued/duplicate live items with the same CacheKey immediately.
            if (acceptedByCacheKey.Count > 0)
            {
                foreach (var dup in _liveItems.Where(i => !i.Test && i.LeaseId != leaseId && acceptedByCacheKey.ContainsKey(i.CacheKey)).ToList())
                {
                    _liveItems.Remove(dup);
                    toComplete.Add((dup, acceptedByCacheKey[dup.CacheKey]));
                }
            }
            if (_liveRecentLeases.TryGetValue(leaseId, out var recent))
            {
                foreach (var doneId in acceptedMap.Keys)
                    recent.Items.Remove(doneId);
                if (recent.Items.Count == 0)
                    _liveRecentLeases.Remove(leaseId);
                else
                    recent.ExpiresAt = now.Add(McpLiveRecentLeaseTtl);
            }
            remainingOnLease = _liveItems.Count(i => i.LeaseId == leaseId);
            remainingQueued = _liveItems.Count(i => i.LeaseId == null);
        }
        foreach (var (item, doneText) in toComplete)
            item.TrySetResultAll(doneText);

        if (errors.Count > 0 || remainingOnLease > 0)
        {
            var parts = new List<string>();
            if (accepted.Count > 0) parts.Add($"已成功回传并生效 {accepted.Count} 条");
            if (errors.Count > 0) parts.Add("校验未通过：" + string.Join("；", errors));
            if (missingIds.Count > 0) parts.Add("尚未提交的 id：" + string.Join(", ", missingIds));
            throw new InvalidOperationException(string.Join("。", parts) + "。请仅针对未通过或未提交的 id 重新调用 rika_submit_live。");
        }

        return new
        {
            status = "submitted",
            accepted = accepted.Count,
            glossaryAdded,
            remainingQueued,
            message = remainingQueued > 0
                ? $"已回传 {accepted.Count} 条，队列中还有 {remainingQueued} 条待译，请立即调用 rika_wait_live 继续。"
                : $"已回传 {accepted.Count} 条；若用户仍在游玩，请继续调用 rika_wait_live 等待下一句。"
        };
    }

    public object ReleaseLiveBatch(string clientId, string leaseId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
            throw new ArgumentException("Invalid clientId.");
        if (string.IsNullOrWhiteSpace(leaseId) || !Regex.IsMatch(leaseId, "\\A[a-f0-9]{32}\\z"))
            throw new ArgumentException("Invalid leaseId.");

        List<LiveWorkItem> toFail;
        lock (_liveLock)
        {
            var now = DateTimeOffset.UtcNow;
            _liveListeners[clientId] = now;
            toFail = _liveItems.Where(i => i.LeaseId == leaseId && (i.ClientId == null || i.ClientId == clientId)).ToList();
            foreach (var item in toFail)
                _liveItems.Remove(item);
            _liveRecentLeases.Remove(leaseId);
        }
        foreach (var item in toFail)
            item.TrySetExceptionAll(new InvalidOperationException("MCP 外部助手已归还当前实时翻译批次。"));

        return new { status = "released", released = toFail.Count };
    }

    private async Task<int> SaveMcpExtractedTermsAsync(string gameId, JsonElement termsArray, IReadOnlyList<AutoGlossaryPair> pairs)
    {
        var candidates = new List<(string Source, string Target, string Note)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in termsArray.EnumerateArray())
        {
            if (candidates.Count >= AutoGlossaryMaxTermsPerBatch) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var source = CleanTerm(ReadStringProp(item, "source"), AutoGlossaryMaxTermLength);
            var target = CleanTerm(ReadStringProp(item, "target"), AutoGlossaryMaxTermLength);
            var note = CleanNote(ReadStringProp(item, "note"), AutoGlossaryMaxNoteLength);
            if (!IsValidExtractedPair(source, target, pairs)) continue;
            if (!seen.Add(source)) continue;
            candidates.Add((source, target, note));
        }
        if (candidates.Count == 0) return 0;

        var added = new List<GlossaryEntry>();
        await _store.UpdateAsync(latest =>
        {
            var existingGameSources = latest.Glossary
                .Where(g => g.GameId == gameId)
                .Select(g => g.Source.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existingGlobal = latest.Glossary
                .Where(g => string.IsNullOrWhiteSpace(g.GameId))
                .Select(g => (Source: g.Source.Trim(), Target: g.Target.Trim()))
                .ToList();

            foreach (var candidate in candidates)
            {
                if (existingGameSources.Contains(candidate.Source)) continue;
                if (existingGlobal.Any(g => string.Equals(g.Source, candidate.Source, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(g.Target, candidate.Target, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var entry = new GlossaryEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    GameId = gameId,
                    Source = candidate.Source,
                    Target = candidate.Target,
                    Note = candidate.Note,
                    AutoExtracted = true
                };
                latest.Glossary.Add(entry);
                existingGameSources.Add(candidate.Source);
                added.Add(entry);
            }
        });

        if (added.Count > 0)
        {
            lock (_autoGlossaryLock)
            {
                _autoGlossaryLastRunAt = DateTimeOffset.UtcNow;
                _autoGlossaryLastError = null;
                _autoGlossaryAdded += added.Count;
                _autoGlossaryLastMessage = $"MCP 实时新增 {added.Count} 个词条：{string.Join("、", added.Take(5).Select(a => $"{a.Source}→{a.Target}"))}{(added.Count > 5 ? "…" : "")}";
            }
            _logs.Write("Info", "glossary", $"MCP 实时提取并新增 {added.Count} 个词条", gameId, null,
                new { terms = added.Select(a => new { a.Source, a.Target, a.Note }) });
        }
        return added.Count;
    }

    private object BuildLiveBatchPayload(string leaseId, IReadOnlyList<LiveWorkItem> items)
    {
        var head = items[0];
        var data = _store.Snapshot();
        var mergedGlossary = items
            .SelectMany(i => i.Glossary)
            .GroupBy(g => g.Source, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(e => e.AutoExtracted).First())
            .OrderBy(g => g.Source, StringComparer.Ordinal)
            .Take(200)
            .Select(g => new { source = g.Source, target = g.Target, note = g.Note })
            .ToArray();
        var instruction = head.Prompt.Replace("{from}", head.From, StringComparison.Ordinal)
            .Replace("{to}", head.To, StringComparison.Ordinal);
        var autoGlossary = !string.IsNullOrWhiteSpace(head.GameId) && data.Settings.GlossaryAutoExtract;

        return new
        {
            status = "batch",
            leaseId,
            expiresInSeconds = (int)McpLiveLeaseDuration.TotalSeconds,
            gameId = head.GameId ?? "",
            gameName = head.GameName,
            sourceLanguage = head.From,
            targetLanguage = head.To,
            instruction,
            context = head.Context,
            glossary = mergedGlossary,
            autoExtractGlossary = autoGlossary,
            rules = "请使用当前助手模型将每条 items[i].source 从 sourceLanguage 翻译为 targetLanguage，并通过 rika_submit_live 回传全部 { id, text }。严格按原顺序保留每条 protectedTokens 中的所有游戏变量、标签、控制符和换行（\\n/\\t），不要增删换行或添加解释。" +
                (autoGlossary ? "当前已开启自动提取词表：若本批出现新的人名、地名、组织、专有物品或技能，可在 rika_submit_live 的 terms 中一并提交（source 须原样出现在原文，target 须原样出现在译文）。" : ""),
            items = items.Select(i => new
            {
                id = i.Id,
                source = i.Source,
                protectedTokens = i.ProtectedTokens
            }).ToArray()
        };
    }

    private static string[] ExtractProtectedTokens(string source)
    {
        var tokens = new List<string>();
        foreach (Match match in ProtectedParts.Matches(source))
        {
            if (match.Value is "\r\n" or "\r" or "\n") tokens.Add("\n");
            else if (match.Value.All(c => c is ' ' or '\t'))
            {
                foreach (var _ in match.Value.Where(c => c == '\t')) tokens.Add("\t");
            }
            else tokens.Add(match.Value);
        }
        return [.. tokens];
    }

    private void SweepLiveStateLocked(DateTimeOffset now)
    {
        foreach (var (client, seenAt) in _liveListeners.ToArray())
        {
            if (now - seenAt > McpLiveListenerTtl)
                _liveListeners.Remove(client);
        }
        foreach (var (leaseId, recent) in _liveRecentLeases.ToArray())
        {
            if (now >= recent.ExpiresAt)
                _liveRecentLeases.Remove(leaseId);
        }
        var releasedAny = false;
        foreach (var item in _liveItems.ToList())
        {
            if (item.LeaseId != null && now >= item.LeaseExpiresAt)
            {
                if (item.Waiters.Count == 0)
                {
                    _liveItems.Remove(item);
                }
                else
                {
                    item.LeaseId = null;
                    item.ClientId = null;
                    releasedAny = true;
                }
            }
        }
        if (releasedAny) SignalLiveQueueLocked();
    }

    private void SignalLiveQueueLocked()
    {
        var current = _liveSignal;
        _liveSignal = NewSignal();
        current.TrySetResult();
    }

    private sealed class LiveWorkItem(
        string Id,
        string RequestId,
        string? GameId,
        string GameName,
        string Source,
        string From,
        string To,
        string Prompt,
        string Context,
        List<GlossaryEntry> Glossary,
        string CacheKey,
        bool Persist,
        bool Test,
        bool Background,
        string[] ProtectedTokens,
        DateTimeOffset EnqueuedAt)
    {
        public string Id { get; } = Id;
        public string RequestId { get; } = RequestId;
        public string? GameId { get; } = GameId;
        public string GameName { get; } = GameName;
        public string Source { get; } = Source;
        public string From { get; } = From;
        public string To { get; } = To;
        public string Prompt { get; } = Prompt;
        public string Context { get; } = Context;
        public List<GlossaryEntry> Glossary { get; } = Glossary;
        public string CacheKey { get; } = CacheKey;
        public bool Persist { get; } = Persist;
        public bool Test { get; } = Test;
        public bool Background { get; set; } = Background;
        public string[] ProtectedTokens { get; } = ProtectedTokens;
        public DateTimeOffset EnqueuedAt { get; } = EnqueuedAt;
        public string? LeaseId { get; set; }
        public string? ClientId { get; set; }
        public DateTimeOffset LeaseExpiresAt { get; set; }
        public List<TaskCompletionSource<string>> Waiters { get; } = [];

        public void TrySetResultAll(string text)
        {
            foreach (var w in Waiters.ToArray()) w.TrySetResult(text);
        }
        public void TrySetCanceledAll()
        {
            foreach (var w in Waiters.ToArray()) w.TrySetCanceled();
        }
        public void TrySetExceptionAll(Exception ex)
        {
            foreach (var w in Waiters.ToArray()) w.TrySetException(ex);
        }
    }

    private sealed record LiveSnapshotItem(
        string Id,
        string? GameId,
        string Source,
        string From,
        string To,
        string CacheKey,
        bool Persist,
        bool Test)
    {
        public static LiveSnapshotItem FromWork(LiveWorkItem item) => new(
            item.Id, item.GameId, item.Source, item.From, item.To, item.CacheKey, item.Persist, item.Test);
    }

    private sealed class LiveRecentLease(string leaseId, string clientId, DateTimeOffset expiresAt, Dictionary<string, LiveSnapshotItem> items)
    {
        public string LeaseId { get; } = leaseId;
        public string ClientId { get; } = clientId;
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        public Dictionary<string, LiveSnapshotItem> Items { get; } = items;
    }
}
