using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Skarb.Api.Common.Abstractions;
using Skarb.Api.Common.Domain;
using Skarb.Api.Common.Persistence;
using Skarb.Api.Common.Services;

namespace Skarb.Api.Infrastructure.Banking.EnableBanking;

/// <summary>
/// IBankProvider for Enable Banking (PKO BP and 2,500+ other European banks).
/// Free for personal use in "restricted production" mode (your own linked accounts).
/// </summary>
public class EnableBankingProvider(
    SkarbDbContext db,
    EnableBankingApiClient api,
    ITransactionIngestor ingestor,
    IOptions<SyncOptions> options,
    ILogger<EnableBankingProvider> logger) : IBankProvider
{
    public string Key => ProviderNames.EnableBanking;

    public async Task<SyncResult> SyncAsync(BankConnection connection, bool full, CancellationToken ct)
    {
        var settings = EnableBankingSettings.From(connection);
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            throw new InvalidOperationException(
                "Bank authorization has not been completed yet. Open Settings and finish linking the bank.");

        var accounts = await db.Accounts
            .Where(a => a.ConnectionId == connection.Id && !a.IsArchived && a.ExternalId != null)
            .ToListAsync(ct);
        var watermarks = await db.LastSyncedByAccountAsync(accounts.Select(a => a.Id).ToList(), ct);

        var newTx = 0;
        foreach (var account in accounts)
        {
            await RefreshBalanceAsync(settings, account, ct);
            newTx += await FetchTransactionsAsync(settings, account,
                !full && watermarks.TryGetValue(account.Id, out var last) ? last : null, ct);
        }

        await db.SaveChangesAsync(ct);
        return new SyncResult(newTx);
    }

    /// <summary>Exchanges the authorization code for a session and upserts the linked bank accounts.</summary>
    public async Task CompleteAuthAsync(BankConnection connection, string code, CancellationToken ct)
    {
        var settings = EnableBankingSettings.From(connection);
        using var doc = await api.CreateSessionAsync(settings, code, ct);

        settings.SessionId = doc.RootElement.GetProperty("session_id").GetString();
        if (doc.RootElement.TryGetProperty("access", out var access) &&
            access.TryGetProperty("valid_until", out var vu) &&
            DateTime.TryParse(vu.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var validUntil))
            settings.ValidUntil = DateTime.SpecifyKind(validUntil, DateTimeKind.Utc);

        // Enable Banking account uids only live as long as the session that issued them, so the
        // re-authorization PSD2 forces every ~90 days hands back new uids for the same accounts.
        // Matching on uid alone turned each renewal into a second set of accounts with the last
        // 90 days pulled onto them again; the IBAN is what survives a renewal.
        var existing = await db.Accounts.Where(a => a.ConnectionId == connection.Id).ToListAsync(ct);
        var claimed = new HashSet<Guid>();

        foreach (var acc in doc.RootElement.GetProperty("accounts").EnumerateArray())
        {
            if (!acc.TryGetProperty("uid", out var uidProp) || uidProp.ValueKind != JsonValueKind.String) continue;
            var uid = uidProp.GetString()!;
            var currency = acc.TryGetProperty("currency", out var cur) ? cur.GetString() ?? "PLN" : "PLN";
            var iban = acc.TryGetProperty("account_id", out var accId) && accId.ValueKind == JsonValueKind.Object &&
                       accId.TryGetProperty("iban", out var i) ? i.GetString() : null;
            // An account the owner deleted stays deleted, even across a re-authorization —
            // which is why deleting one remembers its IBAN rather than its uid (see IgnoreKey).
            if (connection.IgnoredExternalIds.Contains(uid) ||
                (iban is not null && connection.IgnoredExternalIds.Contains(iban))) continue;

            var account = MatchAccount(existing, claimed, uid, iban, currency);
            if (account is not null)
            {
                claimed.Add(account.Id);
                account.ExternalId = uid;
            }
            var product = acc.TryGetProperty("product", out var p) ? p.GetString() : null;
            var name = acc.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString())
                ? n.GetString()! : product ?? $"{connection.DisplayName} ({currency})";

            if (account is null)
            {
                account = new Account
                {
                    Name = name,
                    Bank = connection.DisplayName,
                    Provider = ProviderNames.EnableBanking,
                    ConnectionId = connection.Id,
                    ExternalId = uid,
                    Color = "#0B5FFF",
                };
                db.Accounts.Add(account);
            }

            account.Currency = currency;
            account.Iban = iban ?? account.Iban;
        }

        // Whatever the new session did not hand back (left unticked on the bank's consent
        // screen, or closed) still carries a uid from the dead session. One such call failing
        // with CLOSED_SESSION fails the whole connection every round, so detach it: the
        // account and its history stay, sync just stops asking the bank about it.
        foreach (var stale in existing.Where(a => !claimed.Contains(a.Id) && a.ExternalId is not null))
            stale.ExternalId = null;

        settings.SaveTo(connection);
        connection.Status = ConnectionStatuses.Linked;
        connection.LastError = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The Skarb account a freshly authorized bank account belongs to: the same uid (same
    /// session), else the same IBAN and currency (a renewed session). Each Skarb account is
    /// handed out once, so two bank accounts can never collapse into one.
    /// </summary>
    internal static Account? MatchAccount(
        IReadOnlyList<Account> existing, IReadOnlySet<Guid> claimed, string uid, string? iban, string currency) =>
        existing.FirstOrDefault(a => !claimed.Contains(a.Id) && a.ExternalId == uid)
        ?? (string.IsNullOrWhiteSpace(iban)
            ? null
            : existing.FirstOrDefault(a => !claimed.Contains(a.Id) && a.Iban == iban && a.Currency == currency));

    /// <summary>
    /// What a deleted account is remembered by, so the delete outlives a re-authorization: the
    /// IBAN when the bank gave one, since the uid dies with the session.
    /// </summary>
    internal static string? IgnoreKey(Account account) =>
        !string.IsNullOrWhiteSpace(account.Iban) ? account.Iban : account.ExternalId;

    private async Task RefreshBalanceAsync(EnableBankingSettings settings, Account account, CancellationToken ct)
    {
        try
        {
            using var balances = await api.GetBalancesAsync(settings, account.ExternalId!, ct);
            var first = balances.RootElement.GetProperty("balances").EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object)
            {
                var ba = first.GetProperty("balance_amount");
                account.Balance = decimal.Parse(ba.GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
                account.Currency = ba.GetProperty("currency").GetString() ?? account.Currency;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Balance fetch failed for account {Account}", account.Name);
        }
    }

    private async Task<int> FetchTransactionsAsync(EnableBankingSettings settings, Account account, DateTime? lastKnown, CancellationToken ct)
    {
        var from = lastKnown?.AddDays(-3) ?? DateTime.UtcNow.AddDays(-Math.Max(options.Value.InitialHistoryDays, 90));
        if (options.Value.StartUtc is { } start && from < start) from = start;
        var dateFrom = from.ToString("yyyy-MM-dd");

        var added = 0;
        string? continuationKey = null;
        do
        {
            using var doc = await api.GetTransactionsAsync(settings, account.ExternalId!, dateFrom, continuationKey, ct);
            var incoming = doc.RootElement.GetProperty("transactions").EnumerateArray()
                .Select(tx => MapTransaction(tx, account.Currency))
                .Where(tx => tx is not null)
                .Select(tx => tx!)
                .ToList();
            added += await ingestor.IngestAsync(account, incoming, ct);

            continuationKey = doc.RootElement.TryGetProperty("continuation_key", out var ck) &&
                              ck.ValueKind == JsonValueKind.String ? ck.GetString() : null;
        } while (continuationKey is not null);

        return added;
    }

    private static IncomingTransaction? MapTransaction(JsonElement tx, string accountCurrency)
    {
        var status = tx.TryGetProperty("status", out var st) ? st.GetString() : "BOOK";
        if (status == "PDNG") return null; // skip pending; they arrive again once booked

        var amountObj = tx.GetProperty("transaction_amount");
        var amount = decimal.Parse(amountObj.GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
        var indicator = tx.TryGetProperty("credit_debit_indicator", out var cdi) ? cdi.GetString() : "DBIT";
        amount = indicator == "DBIT" ? -Math.Abs(amount) : Math.Abs(amount);

        // Banks put "[details..., TYPE-CODE]" in remittance_information (PKO: "CARD-PAYMENT",
        // "MOBILE-PAYMENT-C2C", "FEE", ...). Split the type off so it can drive
        // categorization and never pollutes the description.
        var parts = tx.TryGetProperty("remittance_information", out var ri) && ri.ValueKind == JsonValueKind.Array
            ? ri.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
        var typeCode = parts.Count > 1 && LooksLikeTypeCode(parts[^1]) ? parts[^1] : null;
        var details = string.Join(" ", typeCode is null ? parts : parts.Take(parts.Count - 1)).Trim();
        var remittance = string.Join(" ", parts);

        var counterParty = PartyName(tx, amount < 0 ? "creditor" : "debtor");
        var counterIban = PartyIban(tx, amount < 0 ? "creditor_account" : "debtor_account");
        var description = !string.IsNullOrWhiteSpace(counterParty) ? counterParty!
            : !string.IsNullOrWhiteSpace(details) ? CleanCardMerchant(details, typeCode)
            : typeCode ?? "Transaction";

        var dateStr = FirstString(tx, "booking_date", "transaction_date", "value_date");
        var occurredAt = DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : DateTime.UtcNow;

        var externalId = tx.TryGetProperty("entry_reference", out var er) && er.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(er.GetString())
            ? er.GetString()!
            : StableId.From("h_", $"{occurredAt:yyyy-MM-dd}|{amount}|{description}|{remittance}");

        return new IncomingTransaction(
            externalId, amount,
            amountObj.GetProperty("currency").GetString() ?? accountCurrency,
            description, occurredAt, TransactionSources.Sync)
        {
            CounterParty = counterParty,
            CounterIban = counterIban,
            TypeCode = typeCode,
            Note = string.IsNullOrWhiteSpace(remittance) || remittance == description ? null : remittance,
        };
    }

    /// <summary>"CARD-PAYMENT", "TRANSFER-IN", "FEE" — uppercase letters/digits joined by dashes, no spaces.</summary>
    internal static bool LooksLikeTypeCode(string s) =>
        s.Length is >= 3 and <= 40 && s.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '-');

    // PKO card rows arrive as CITY+MERCHANT+COUNTRY glued together, e.g. "WARSZAWAJMP S.A. BIEDRONKA 7184PL"
    // or "DUBLINANTHROPIC* CLAUDE SUBIE". Best-effort cleanup: strip a trailing 2-letter country
    // and a leading known city prefix; the raw text stays in the note for search.
    private static readonly string[] CityPrefixes =
    [
        "WARSZAWA", "KRAKOW", "KRAKÓW", "WROCLAW", "WROCŁAW", "POZNAN", "POZNAŃ", "GDANSK", "GDAŃSK",
        "LODZ", "ŁÓDŹ", "KATOWICE", "LUBLIN", "SZCZECIN", "BYDGOSZCZ", "DUBLIN", "LONDON", "AMSTERDAM",
        "BERLIN", "PARIS", "SAN JUAN", "KOSHICE", "KYIV", "KIEV", "LWOW", "LVIV",
    ];

    internal static string CleanCardMerchant(string details, string? typeCode)
    {
        if (typeCode is null || !typeCode.StartsWith("CARD", StringComparison.Ordinal)) return details;
        var s = details;
        // PKO always appends the ISO country code to card descriptors ("...COFFEE.PLPL",
        // "...7184PL", "...GymBeamSK"), so on card rows a trailing [A-Z]{2} is always the
        // country and safe to drop. Abbreviations like "S.A." end in '.', so they're never hit.
        if (s.Length > 4 && char.IsAsciiLetterUpper(s[^1]) && char.IsAsciiLetterUpper(s[^2]))
            s = s[..^2];
        foreach (var city in CityPrefixes)
        {
            if (s.StartsWith(city, StringComparison.OrdinalIgnoreCase) && s.Length > city.Length + 2)
            {
                s = s[city.Length..].TrimStart();
                break;
            }
        }
        return s.Length >= 3 ? s : details;
    }

    private static string? PartyName(JsonElement tx, string prop) =>
        tx.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Object &&
        p.TryGetProperty("name", out var n) ? n.GetString() : null;

    private static string? PartyIban(JsonElement tx, string prop) =>
        tx.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Object &&
        p.TryGetProperty("iban", out var i) ? i.GetString() : null;

    private static string? FirstString(JsonElement tx, params string[] props)
    {
        foreach (var prop in props)
        {
            if (tx.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }
}
