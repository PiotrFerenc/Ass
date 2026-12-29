using System.Globalization;
using Ass.Application.Models;

namespace Ass.Cli.Adapters;

/// <summary>
/// Cumulative token usage of the running session (fed from TurnCompleted, plus late sub-agent usage), optional cost from the configured prices and the
/// optional session token budget. Thread-safe: events may be rendered from a background pump.
/// </summary>
public sealed class SessionUsage
{
    private readonly object _lock = new();
    private long _in;
    private long _out;
    private int _turns;
    private long _subAgent;
    private long _cached;
    private int _calls;
    private decimal? _cachedPrice;
    private long _budgetBaseline;
    private bool _blocked;
    private decimal? _inPrice;
    private decimal? _outPrice;
    private long? _budget;
    private long _lastIn;
    private int _contextWindow;
    private bool _contextWarned;
    private int _compactionPercent = ContextWarnPercent;

    public long InputTokens { get { lock (_lock) return _in; } }
    public long OutputTokens { get { lock (_lock) return _out; } }
    public long TotalTokens { get { lock (_lock) return _in + _out; } }
    public int Turns { get { lock (_lock) return _turns; } }
    /// <summary>Tokens (input + output) spent by sub-agents (delegate); already included in the totals.</summary>
    public long SubAgentTokens { get { lock (_lock) return _subAgent; } }
    public long? Budget { get { lock (_lock) return _budget; } }

    /// <summary>Input tokens the endpoint reported as read from its prompt cache; a part of <see cref="InputTokens"/>, not an addition to it.</summary>
    public long CachedInputTokens { get { lock (_lock) return Math.Min(_cached, _in); } }
    /// <summary>Model calls that reported usage (main agent and sub-agents).</summary>
    public int ModelCalls { get { lock (_lock) return _calls; } }
    /// <summary>Share of the input tokens that came from the prompt cache, 0-100.</summary>
    public int CachedInputPercent { get { lock (_lock) return _in <= 0 ? 0 : (int)Math.Round(Math.Min(_cached, _in) * 100.0 / _in); } }

    /// <summary>From this many model calls on, a cached count of zero is worth telling the user about (the first call of a session can never hit a cache).</summary>
    public const int MinCallsForCacheVerdict = 3;
    /// <summary>
    /// True when the session made several model calls and the endpoint never reported a cached input token: every call resends the same
    /// system prompt and tool definitions, so with working prompt caching the count could not stay at zero.
    /// </summary>
    public bool NoCacheReported { get { lock (_lock) return _calls >= MinCallsForCacheVerdict && _cached == 0 && _in > 0; } }

    /// <summary>True after the user declined to continue past the budget; turns are refused until <see cref="ResetBudget"/> or <see cref="Reset"/>.</summary>
    public bool Blocked { get { lock (_lock) return _blocked; } }

    /// <summary>Tokens counted against the budget (total minus what was already accepted/reset).</summary>
    public long BudgetUsed { get { lock (_lock) return _in + _out - _budgetBaseline; } }

    public bool OverBudget { get { lock (_lock) return _budget is { } b && _in + _out - _budgetBaseline > b; } }

    /// <summary>Cost in the configured currency, or null unless BOTH prices are set.</summary>
    public decimal? Cost
    {
        get
        {
            lock (_lock)
            {
                if (_inPrice is not { } pi || _outPrice is not { } po) return null;
                // Assumption (OpenAI-style usage): cached tokens are INCLUDED in the input count (prompt_tokens contains
                // prompt_tokens_details.cached_tokens), so the cached part is taken out of the input before it is priced separately.
                // An endpoint that reports cached tokens on top of the input count would be undercharged here by cached x input price.
                // Without a cached price nothing changes: every input token costs the input price.
                if (_cachedPrice is not { } pc) return _in * pi / 1_000_000m + _out * po / 1_000_000m;
                var cached = Math.Min(_cached, _in);
                return (_in - cached) * pi / 1_000_000m + cached * pc / 1_000_000m + _out * po / 1_000_000m;
            }
        }
    }

    /// <summary>
    /// Adds one turn. <paramref name="input"/> and <paramref name="output"/> are the whole turn including sub-agents (of which
    /// <paramref name="subAgent"/>); <paramref name="lastCallInput"/> is the main agent's last call and alone drives the context fill.
    /// <paramref name="cachedInput"/> is the part of <paramref name="input"/> read from the prompt cache, <paramref name="modelCalls"/> the calls that reported usage.
    /// </summary>
    public void Add(long? input, long? output, long? lastCallInput = null, long? subAgent = null, long? cachedInput = null, int modelCalls = 0)
    {
        lock (_lock)
        {
            // Without a last-call figure the turn total stands in for it, but never the part spent by sub-agents: their conversations are not this context.
            var context = lastCallInput ?? (subAgent is > 0 ? null : input);
            if (context is > 0) _lastIn = context.Value;
            _in += Math.Max(0, input ?? 0);
            _out += Math.Max(0, output ?? 0);
            _subAgent += Math.Max(0, subAgent ?? 0);
            _cached += Math.Max(0, cachedInput ?? 0);
            _calls += Math.Max(0, modelCalls);
            _turns++;
        }
    }

    /// <summary>
    /// Adds sub-agent usage that became known after its turn was already reported (the turn was cancelled while a sub-agent model call
    /// was in flight). It was spent in this session, so totals, cost and budget count it, but it is no turn of its own and says nothing
    /// about the context fill.
    /// </summary>
    public void AddLateSubAgent(long input, long output, long cachedInput, int modelCalls)
    {
        lock (_lock)
        {
            input = Math.Max(0, input); output = Math.Max(0, output);
            _in += input;
            _out += output;
            _subAgent += input + output;
            _cached += Math.Max(0, cachedInput);
            _calls += Math.Max(0, modelCalls);
        }
    }

    /// <summary>New session (/clear, /resume, model change): totals, budget window and the block are cleared.</summary>
    public void Reset()
    {
        lock (_lock) { _in = _out = 0; _subAgent = 0; _cached = 0; _calls = 0; _lastIn = 0; _contextWarned = false; _turns = 0; _budgetBaseline = 0; _blocked = false; }
    }

    /// <summary>Starts a fresh budget window from the current total and lifts the block (/budget reset, or the user chose to continue).</summary>
    public void ResetBudget()
    {
        lock (_lock) { _budgetBaseline = _in + _out; _blocked = false; }
    }

    /// <summary>
    /// Returns the context fill percentage (input tokens of the last turn vs the context window) once, when it first reaches
    /// <see cref="ContextWarnPercent"/>; null otherwise. Re-arms after <see cref="Reset"/>.
    /// </summary>
    public int? TakeContextWarning()
    {
        lock (_lock)
        {
            if (_contextWarned || _contextWindow <= 0) return null;
            var pct = (int)(_lastIn * 100 / _contextWindow);
            if (pct < (_compactionPercent > 0 ? _compactionPercent : ContextWarnPercent)) return null;
            _contextWarned = true;
            return pct;
        }
    }

    /// <summary>
    /// Share of the context window the last reported model call filled, or null before the first one. The agent reports it once per turn
    /// (with <c>TurnCompleted</c>), so it does not move while a turn runs.
    /// </summary>
    public int? ContextPercent { get { lock (_lock) return _contextWindow <= 0 || _lastIn <= 0 ? null : (int)(_lastIn * 100 / _contextWindow); } }

    /// <summary>True from <see cref="ContextNearPercent"/> points below the threshold at which compaction is offered (or, without the offer, the warning shown).</summary>
    public bool ContextNearLimit
    {
        get { lock (_lock) return _contextWindow > 0 && _lastIn * 100 / _contextWindow >= (_compactionPercent > 0 ? _compactionPercent : ContextWarnPercent) - ContextNearPercent; }
    }

    private const int ContextNearPercent = 10;
    public const int ContextWarnPercent = 75;

    /// <summary>True when automatic compaction is offered (Ass:CompactionThresholdPercent greater than 0).</summary>
    public bool CompactionEnabled { get { lock (_lock) return _compactionPercent > 0; } }

    public void Block() { lock (_lock) _blocked = true; }

    public void Configure(AssSettings settings)
    {
        lock (_lock)
        {
            _inPrice = settings.InputPricePerMillionTokens;
            _outPrice = settings.OutputPricePerMillionTokens;
            _cachedPrice = settings.CachedInputPricePerMillionTokens;
            _contextWindow = settings.MaxContextWindowTokens;
            _compactionPercent = Math.Clamp(settings.CompactionThresholdPercent, 0, 100);
            _budget = settings.SessionTokenBudget is > 0 ? settings.SessionTokenBudget : null;
        }
    }

    /// <summary>"12.4k/3.1k tok" or "12.4k/3.1k tok · $0.12".</summary>
    public string FormatCompact()
    {
        var s = $"{Compact(InputTokens)}/{Compact(OutputTokens)} tok";
        return Cost is { } c ? $"{s} · {FormatCost(c)}" : s;
    }

    public static string Compact(long n) => n switch
    {
        < 1_000 => n.ToString(CultureInfo.InvariantCulture),
        < 1_000_000 => (n / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => (n / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M",
    };

    public static string FormatCost(decimal cost) =>
        "$" + (cost < 0.01m && cost > 0 ? cost.ToString("0.0000", CultureInfo.InvariantCulture) : cost.ToString("0.00", CultureInfo.InvariantCulture));
}
