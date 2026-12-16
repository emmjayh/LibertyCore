using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;

namespace LibertyCore.World.OpenWorld;

/// <summary>
/// Builds the Solisium Noticeboard / Special Shop listing (<c>S2C 0x1234677B</c>) from the embedded
/// <c>noticeboard_products.json</c> catalog, re-anchoring per-product stock reset timers to the current clock.
/// </summary>
/// <remarks>
/// Verified from <c>captures/chatnoticeboard.pcapng [2370]/[2399]/[2438]</c>: every query returns the same
/// 656-product list in identical order; only <c>#6 board_key</c> changes with the selected tab. Daily stock
/// (<c>reset_type</c> 0/1) resets at 06:00 UTC and monthly stock (<c>reset_type</c> 2) on the 1st at 06:00 UTC.
/// </remarks>
public static class NoticeboardCatalog
{
    public const string DefaultFilterTag = "None";
    public const string DefaultBoardKey = "c_0127_Pack";

    private static readonly TimeSpan ResetTimeOfDayUtc = TimeSpan.FromHours(6);

    public static ZoneNoticeboardResponse BuildResponse(
        IReadOnlyList<NoticeboardProductRecord> products,
        string boardKey,
        DateTimeOffset now)
    {
        var response = new ZoneNoticeboardResponse
        {
            FilterTag = DefaultFilterTag,
            BoardKey = string.IsNullOrWhiteSpace(boardKey) ? DefaultBoardKey : boardKey
        };

        long nextDaily = NextDailyResetUnix(now);
        long nextMonthly = NextMonthlyResetUnix(now);
        foreach (NoticeboardProductRecord record in products)
        {
            response.Products.Add(BuildProduct(record, nextDaily, nextMonthly));
        }

        return response;
    }

    public static long NextDailyResetUnix(DateTimeOffset now)
    {
        DateTimeOffset utc = now.ToUniversalTime();
        DateTimeOffset candidate = new DateTimeOffset(utc.Date, TimeSpan.Zero).Add(ResetTimeOfDayUtc);
        if (candidate <= utc)
        {
            candidate = candidate.AddDays(1);
        }

        return candidate.ToUnixTimeSeconds();
    }

    public static long NextMonthlyResetUnix(DateTimeOffset now)
    {
        DateTimeOffset utc = now.ToUniversalTime();
        DateTimeOffset candidate = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).Add(ResetTimeOfDayUtc);
        if (candidate <= utc)
        {
            candidate = candidate.AddMonths(1);
        }

        return candidate.ToUnixTimeSeconds();
    }

    private static ZoneNoticeboardProduct BuildProduct(NoticeboardProductRecord record, long nextDaily, long nextMonthly)
    {
        var product = new ZoneNoticeboardProduct
        {
            ProductId = record.ProductId,
            Time8 = Timestamp(record.Time8Unix),
            Time9 = Timestamp(record.Time9Unix),
            Time10 = Timestamp(record.Time10Unix)
        };

        foreach (NoticeboardProductItem item in record.Items)
        {
            product.Items.Add(new ZoneNoticeboardProductItem { ItemId = item.ItemId, Count = item.Count });
        }

        foreach (NoticeboardProductPrice price in record.Prices)
        {
            product.Prices.Add(new ZoneNoticeboardPrice
            {
                Kind = price.Kind,
                Value = price.Value,
                Flag = price.Flag,
                CurrencyGuid = price.CurrencyGuid
            });
        }

        if (record.Limit is { } limit)
        {
            product.Limit = new ZoneNoticeboardLimit { Kind = limit.Kind, Value = limit.Value };
        }

        if (record.Cost is { } cost)
        {
            product.Cost = new ZoneNoticeboardCost { CurrencyGuid = cost.CurrencyGuid, Amount = cost.Amount };
        }

        if (record.Stock is { } stock)
        {
            product.Stock = new ZoneNoticeboardStock
            {
                Kind = stock.Kind,
                ProductId = record.ProductId,
                Counter = new ZoneNoticeboardStockCounter
                {
                    CounterFlag = stock.CounterFlag,
                    Remaining = stock.Remaining,
                    Maximum = stock.Maximum
                }
            };

            if (stock.HasReset)
            {
                product.Stock.Reset = new ZoneNoticeboardStockReset
                {
                    ResetType = stock.ResetType,
                    NextReset = Timestamp(stock.ResetType == 2 ? nextMonthly : nextDaily)
                };
            }
        }

        return product;
    }

    private static ZoneNoticeboardTimestamp? Timestamp(long unixSeconds) =>
        unixSeconds > 0 ? new ZoneNoticeboardTimestamp { UnixSeconds = unixSeconds } : null;
}
