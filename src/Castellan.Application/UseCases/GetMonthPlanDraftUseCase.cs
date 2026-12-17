using Castellan.Application.Repositories;
using Castellan.Domain;
using Castellan.Domain.Aggregates;
using Castellan.Domain.ValueObjects;

namespace Castellan.Application.UseCases;

/// <summary>
/// Co pokazać na ekranie planowania: zapisany plan miesiąca, a gdy go nie ma — plan
/// poprzedniego miesiąca jako punkt wyjścia, plus to, ile w poprzednim miesiącu
/// NAPRAWDĘ poszło na każdą kategorię.
/// </summary>
/// <param name="PreviousSpending">
/// Wydane w poprzednim miesiącu, kategoria po kategorii, jako liczby dodatnie.
/// Kategorie bez wydatków w ogóle się tu nie pojawiają.
/// </param>
public sealed record MonthPlanDraft(
    MonthBudget? Budget,
    MonthBudget? Template,
    IReadOnlyDictionary<CategoryId, Money> PreviousSpending)
{
    public bool IsCarriedOver => Budget is null && Template is not null;

    /// <summary>Suma wydatków poprzedniego miesiąca — podpowiedź dla całego planu.</summary>
    public Money PreviousSpendingTotal => new(PreviousSpending.Values.Sum(m => m.Grosze));
}

public sealed class GetMonthPlanDraftUseCase(
    IMonthBudgetRepository budgets,
    ITransactionRepository transactions)
{
    public async Task<MonthPlanDraft> ExecuteAsync(YearMonth month, CancellationToken ct = default)
    {
        var budget = await budgets.GetForMonthAsync(month, ct);

        // Poprzedni miesiąc TYLKO wtedy, gdy planu nie ma. Wydatki stałe powtarzają się
        // co miesiąc, a przepisywanie kilkunastu kopert od zera to praca, którą aplikacja
        // ma odbierać, nie zadawać.
        //
        // Zaplanowany miesiąc zostaje nietknięty — inaczej koperta świadomie ustawiona
        // na zero wracałaby z poprzednią kwotą przy każdym wejściu na ekran, po cichu
        // nadpisując decyzję.
        var previous = month.Previous();
        var template = budget is null ? await budgets.GetForMonthAsync(previous, ct) : null;

        return new MonthPlanDraft(budget, template, await SpendingAsync(previous, ct));
    }

    /// <summary>
    /// Ta sama definicja co kwota w kopercie (<see cref="GetMonthOverviewUseCase"/>):
    /// suma nieodrzuconych transakcji kategorii, ze zmienionym znakiem. Musi się zgadzać,
    /// bo plan ustawiony z tej podpowiedzi będzie porównywany właśnie z kopertą — gdyby
    /// liczby powstawały inaczej, plan „dokładnie tyle, ile wydałam" i tak pokazywałby
    /// przekroczenie albo niedobór.
    ///
    /// Kategorie na plusie (sam zwrot, pieniądze wyjęte z rezerw) wypadają: wydatek
    /// ujemny nie jest kwotą, którą da się zaplanować.
    /// </summary>
    private async Task<IReadOnlyDictionary<CategoryId, Money>> SpendingAsync(
        YearMonth month, CancellationToken ct)
    {
        var txs = await transactions.ListForMonthAsync(month, ct);

        return txs
            .Where(t => !t.IsExcludedFromCalculations)
            .GroupBy(t => t.CategoryId)
            .Select(g => (Category: g.Key, Spent: -g.Sum(t => t.Amount.Grosze)))
            .Where(x => x.Spent > 0)
            .ToDictionary(x => x.Category, x => new Money(x.Spent));
    }
}
