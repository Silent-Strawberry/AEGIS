using BotMercati.Core.Model;
using BotMercati.Core.Strategies;

namespace BotMercati.Tests.Core;
public sealed class ScriptedStrategy(Func<MarketSnapshot, PositionState?, Signal> decide) : IStrategy
{
    public string Id => "scripted";
    public string ParamsHash => "test";
    public Signal Evaluate(MarketSnapshot s, PositionState? p, PortfolioContext pf) => decide(s, p);
}
