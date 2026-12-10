using Skarb.Api.Common.Domain;
using Skarb.Api.Infrastructure.Banking.EnableBanking;

namespace Skarb.Api.Tests;

/// <summary>
/// Enable Banking hands out new account uids with every session, and PSD2 forces a new
/// session every ~90 days. These pin how a renewed session finds the accounts it already has,
/// so a renewal never doubles the accounts or their history.
/// </summary>
public class EnableBankingAccountMatchTests
{
    // Synthetic IBAN-shaped strings; nothing here is a real account.
    private const string PlnIban = "PL00111122223333444455556666";
    private const string EurIban = "PL00999988887777666655554444";

    private static Account Acc(string? uid, string? iban, string currency) =>
        new() { ExternalId = uid, Iban = iban, Currency = currency };

    [Fact]
    public void Same_uid_matches_within_a_session()
    {
        var pln = Acc("uid-1", PlnIban, "PLN");
        var match = EnableBankingProvider.MatchAccount([pln], new HashSet<Guid>(), "uid-1", PlnIban, "PLN");
        Assert.Same(pln, match);
    }

    [Fact]
    public void A_renewed_session_finds_the_account_by_iban_when_the_uid_changed()
    {
        var pln = Acc("old-uid", PlnIban, "PLN");
        var eur = Acc("old-uid-2", EurIban, "EUR");
        var match = EnableBankingProvider.MatchAccount([pln, eur], new HashSet<Guid>(), "new-uid", EurIban, "EUR");
        Assert.Same(eur, match);
    }

    [Fact]
    public void Same_iban_in_another_currency_is_a_different_account()
    {
        var pln = Acc("old-uid", PlnIban, "PLN");
        var match = EnableBankingProvider.MatchAccount([pln], new HashSet<Guid>(), "new-uid", PlnIban, "EUR");
        Assert.Null(match);
    }

    [Fact]
    public void An_account_already_claimed_this_session_is_not_handed_out_twice()
    {
        var pln = Acc("old-uid", PlnIban, "PLN");
        var match = EnableBankingProvider.MatchAccount([pln], new HashSet<Guid> { pln.Id }, "new-uid", PlnIban, "PLN");
        Assert.Null(match);
    }

    [Fact]
    public void Without_an_iban_only_the_uid_can_match()
    {
        var noIban = Acc("old-uid", null, "PLN");
        Assert.Null(EnableBankingProvider.MatchAccount([noIban], new HashSet<Guid>(), "new-uid", null, "PLN"));
    }

    [Fact]
    public void A_detached_account_is_picked_up_again_by_iban()
    {
        // Left out of one consent (uid cleared), ticked again in the next.
        var detached = Acc(null, PlnIban, "PLN");
        var match = EnableBankingProvider.MatchAccount([detached], new HashSet<Guid>(), "new-uid", PlnIban, "PLN");
        Assert.Same(detached, match);
    }

    [Fact]
    public void A_deleted_account_is_remembered_by_iban_so_the_delete_outlives_the_session()
    {
        Assert.Equal(PlnIban, EnableBankingProvider.IgnoreKey(Acc("uid-1", PlnIban, "PLN")));
        Assert.Equal("uid-1", EnableBankingProvider.IgnoreKey(Acc("uid-1", null, "PLN")));
    }
}
