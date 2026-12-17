using Castellan.Application.UseCases;
using Castellan.Domain;
using Castellan.Domain.Aggregates;
using Castellan.Domain.ValueObjects;
using Castellan.Infrastructure.Data;
using Castellan.Infrastructure.Repositories;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Castellan.Infrastructure.Tests;

/// <summary>
/// Planowanie w odniesieniu do tego, co naprawdę poszło miesiąc wcześniej.
///
/// Plan brany z sufitu rozmija się z życiem i koperta świeci na czerwono w połowie
/// miesiąca. Kwota sprzed miesiąca jest jedyną liczbą, którą naprawdę widać — ekran
/// planowania podaje ją przy każdej kopercie.
///
/// Definicja musi być ta sama co kwota w kopercie, inaczej plan ustawiony „dokładnie
/// na tyle, ile wydałam" i tak pokazywałby przekroczenie albo niedobór.
/// </summary>
public class PlanFromPreviousSpendingTests
{
    private const long Lidl      = 31_361;
    private const long Biedronka =  5_266;
    private const long Zwrot     =  1_200;

    [Fact]
    public async Task The_hint_matches_what_the_envelope_showed_that_month()
    {
        var dbPath = NewDbPath();
        try
        {
            using var db = await SetupAsync(dbPath);
            var (zakupy, _) = await FixtureAsync(db);
            var poprzedni = YearMonth.Current.Previous();

            await AddAsync(db, zakupy, -Lidl, poprzedni);
            await AddAsync(db, zakupy, -Biedronka, poprzedni);
            await AddAsync(db, zakupy, Zwrot, poprzedni);

            var podpowiedz = (await DraftAsync(db)).PreviousSpending[zakupy];
            var koperta = (await OverviewAsync(db, poprzedni))!.Envelopes.Single(e => e.CategoryId == zakupy);

            podpowiedz.Grosze.Should().Be(Lidl + Biedronka - Zwrot, "zwrot pomniejsza wydatek");
            podpowiedz.Grosze.Should().Be(-koperta.Actual.Grosze,
                "to ma być ta sama liczba, którą koperta pokazywała w tamtym miesiącu");
        }
        finally
        {
            Cleanup(dbPath);
        }
    }

    [Fact]
    public async Task Transfers_and_fund_paid_expenses_do_not_inflate_the_hint()
    {
        var dbPath = NewDbPath();
        try
        {
            using var db = await SetupAsync(dbPath);
            var (zakupy, _) = await FixtureAsync(db);
            var poprzedni = YearMonth.Current.Previous();

            await AddAsync(db, zakupy, -Lidl, poprzedni);
            await AddAsync(db, zakupy, -50_000, poprzedni, transfer: true);
            await AddAsync(db, zakupy, -70_000, poprzedni, zFunduszu: true);

            // Jedno i drugie wypada z budżetu miesiąca, więc nie jest kwotą,
            // którą trzeba na ten miesiąc zaplanować.
            (await DraftAsync(db)).PreviousSpending[zakupy].Grosze.Should().Be(Lidl);
        }
        finally
        {
            Cleanup(dbPath);
        }
    }

    [Fact]
    public async Task A_category_that_only_got_money_back_has_no_hint()
    {
        var dbPath = NewDbPath();
        try
        {
            using var db = await SetupAsync(dbPath);
            var (zakupy, zdrowie) = await FixtureAsync(db);
            var poprzedni = YearMonth.Current.Previous();

            await AddAsync(db, zakupy, -Lidl, poprzedni);
            await AddAsync(db, zdrowie, 20_000, poprzedni);   // sam zwrot, nic nie wydano

            var draft = await DraftAsync(db);

            // Wydatek ujemny nie jest kwotą, którą da się zaplanować.
            draft.PreviousSpending.Should().NotContainKey(zdrowie);
            draft.PreviousSpendingTotal.Grosze.Should().Be(Lidl);
        }
        finally
        {
            Cleanup(dbPath);
        }
    }

    [Fact]
    public async Task Only_the_previous_month_counts()
    {
        var dbPath = NewDbPath();
        try
        {
            using var db = await SetupAsync(dbPath);
            var (zakupy, _) = await FixtureAsync(db);

            await AddAsync(db, zakupy, -Lidl, YearMonth.Current.Previous());
            await AddAsync(db, zakupy, -90_000, YearMonth.Current.Previous().Previous());
            await AddAsync(db, zakupy, -80_000, YearMonth.Current);

            (await DraftAsync(db)).PreviousSpending[zakupy].Grosze.Should().Be(Lidl);
        }
        finally
        {
            Cleanup(dbPath);
        }
    }

    [Fact]
    public async Task The_hint_shows_up_even_when_the_month_is_already_planned()
    {
        var dbPath = NewDbPath();
        try
        {
            using var db = await SetupAsync(dbPath);
            var (zakupy, _) = await FixtureAsync(db);

            await AddAsync(db, zakupy, -Lidl, YearMonth.Current.Previous());
            await PlanAsync(db, YearMonth.Current, zakupy, 400_000);

            var draft = await DraftAsync(db);

            // Przepisywanie planu z poprzedniego miesiąca jest wyłączone, gdy plan już
            // istnieje — ale podpowiedź nie nadpisuje niczego sama, więc ma być zawsze.
            draft.IsCarriedOver.Should().BeFalse();
            draft.Budget.Should().NotBeNull();
            draft.PreviousSpending[zakupy].Grosze.Should().Be(Lidl);
        }
        finally
        {
            Cleanup(dbPath);
        }
    }

    private static Task<MonthPlanDraft> DraftAsync(CastellanDbContext db)
    {
        db.ChangeTracker.Clear();
        return new GetMonthPlanDraftUseCase(
            new MonthBudgetRepository(db), new TransactionRepository(db))
            .ExecuteAsync(YearMonth.Current);
    }

    private static Task<MonthOverview?> OverviewAsync(CastellanDbContext db, YearMonth month)
    {
        db.ChangeTracker.Clear();
        return new GetMonthOverviewUseCase(
            new MonthBudgetRepository(db), new CategoryRepository(db), new TransactionRepository(db))
            .ExecuteAsync(month);
    }

    private static async Task PlanAsync(
        CastellanDbContext db, YearMonth month, CategoryId kategoria, long grosze)
    {
        db.ChangeTracker.Clear();
        await new PlanMonthUseCase(new MonthBudgetRepository(db), new UnitOfWork(db)).ExecuteAsync(
            new PlanMonthUseCase.Input(
                month, new Money(2_000_000),
                [new PlanMonthUseCase.EnvelopeInput(kategoria, new Money(grosze))],
                []));
        db.ChangeTracker.Clear();
    }

    private static async Task AddAsync(
        CastellanDbContext db, CategoryId kategoria, long grosze, YearMonth month,
        bool transfer = false, bool zFunduszu = false)
    {
        db.ChangeTracker.Clear();
        var account = await db.Accounts.FirstAsync();
        var kiedy = new DateTimeOffset(new DateTime(month.Year, month.Month, 15, 12, 0, 0, DateTimeKind.Local));
        var tx = Transaction.CreateManual(account.Id, new Money(grosze), kiedy, kategoria);

        if (transfer) tx.SetTransferGroup(Guid.NewGuid());
        if (zFunduszu) tx.PayFromFund((await db.Funds.FirstAsync()).Id);

        db.Transactions.Add(tx);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<(CategoryId zakupy, CategoryId zdrowie)> FixtureAsync(CastellanDbContext db)
    {
        db.Accounts.Add(Account.Create(
            "ING osobisty", AccountKind.Checking, new Money(2_000_000), DateTimeOffset.UtcNow.AddYears(-2)));
        db.Funds.Add(Fund.Create("Wakacje", FundKind.Vacation, new Money(1_000_000), null));
        var zakupy = Category.Create("Produkty do domu", CategoryKind.Expense);
        var zdrowie = Category.Create("Zdrowie i apteka", CategoryKind.Expense);
        db.Categories.AddRange(zakupy, zdrowie);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Koperta w poprzednim miesiącu, żeby dało się porównać podpowiedź z jej kwotą.
        await PlanAsync(db, YearMonth.Current.Previous(), zakupy.Id, 400_000);

        return (zakupy.Id, zdrowie.Id);
    }

    private static async Task<CastellanDbContext> SetupAsync(string dbPath)
    {
        var options = new DbContextOptionsBuilder<CastellanDbContext>()
            .UseSqlite($"Data Source={dbPath}").Options;
        var db = new CastellanDbContext(options);
        await db.Database.MigrateAsync();
        return db;
    }

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"castellan_plan_{Guid.NewGuid():N}.db");

    private static void Cleanup(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            try { File.Delete(p); } catch (IOException) { }
    }
}
