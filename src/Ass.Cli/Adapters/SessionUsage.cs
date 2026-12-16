using System.Globalization;
using Ass.Application.Models;

namespace Ass.Cli.Adapters;

/// <summary>
/// Cumulative token usage of the running session (fed from TurnCompleted), optional cost from the configured prices and the
/// optional session token budget. Thread-safe: events may be rendered from a background pump.
/// </summary>
public sealed class SessionUsage
{
    private readonly object _lock = new();
    private long _in;
    private long _out;
    private int _turns;
    private long _budgetBaseline;
    private bool _blocked;
    private decimal? _inPrice;
    private decimal? _outPrice;
    private long? _budget;

    public long InputTokens { get { lock (_lock) return _in; } }
    public long OutputTokens { get { lock (_lock) return _out; } }
    public long TotalTokens { get { lock (_lock) return _in + _out; } }
    public int Turns { get { lock (_lock) return _turns; } }
    public long? Budget { get { lock (_lock) return _budget; } }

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
                return _in * pi / 1_000_000m + _out * po / 1_000_000m;
            }
        }
    }

    public void Add(long? input, long? output)
    {
        lock (_lock)
        {
            _in += Math.Max(0, input ?? 0);
            _out += Math.Max(0, output ?? 0);
            _turns++;
        }
    }

    /// <summary>New session (/clear, /resume, model change): totals, budget window and the block are cleared.</summary>
    public void Reset()
    {
        lock (_lock) { _in = _out = 0; _turns = 0; _budgetBaseline = 0; _blocked = false; }
    }

    /// <summary>Starts a fresh budget window from the current total and lifts the block (/budget reset, or the user chose to continue).</summary>
    public void ResetBudget()
    {
        lock (_lock) { _budgetBaseline = _in + _out; _blocked = false; }
    }

    public void Block() { lock (_lock) _blocked = true; }

    public void Configure(AssSettings settings)
    {
        lock (_lock)
        {
            _inPrice = settings.InputPricePerMillionTokens;
            _outPrice = settings.OutputPricePerMillionTokens;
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
