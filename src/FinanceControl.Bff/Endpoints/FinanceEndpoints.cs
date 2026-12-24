using FinanceControl.Bff.Clients.Finance;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Notifications;

namespace FinanceControl.Bff.Endpoints;

public static class FinanceEndpoints
{
    public static RouteGroupBuilder MapFinanceEndpoints(this RouteGroupBuilder group)
    {
        var finance = group.MapGroup("/finance")
            .WithTags("Finance")
            .RequireAuthorization();

        finance.MapFinanceImports();

        finance.MapGet("/summary", async (
                string? month,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetMonthlySummaryAsync(month, cancellationToken)))
            .WithName("GetFinanceSummary")
            .Produces<FinanceSummaryResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/trends", async (
                string? month,
                int? months,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetTrendAsync(month, months ?? 6, cancellationToken)))
            .WithName("GetFinanceTrends")
            .Produces<FinanceTrendResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/categories", async (
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetCategoriesAsync(cancellationToken)))
            .WithName("GetFinanceCategories")
            .Produces<IReadOnlyList<FinanceCategoryResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/categories", async (
                FinanceCategoryRequest request,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                var category = await client.CreateCategoryAsync(request, cancellationToken);
                return Results.Created($"/api/v1/finance/categories/{category.Id}", category);
            })
            .WithName("CreateFinanceCategory")
            .Produces<FinanceCategoryResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/categories/{id:long}", async (
                long id,
                FinanceCategoryRequest request,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.UpdateCategoryAsync(id, request, cancellationToken)))
            .WithName("UpdateFinanceCategory")
            .Produces<FinanceCategoryResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/categories/{id:long}", async (
                long id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteCategoryAsync(id, cancellationToken);
                return Results.NoContent();
            })
            .WithName("DeleteFinanceCategory")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/incomes", async (
                DateOnly? from,
                DateOnly? to,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetIncomesAsync(from, to, cancellationToken)))
            .WithName("GetIncomes")
            .Produces<IReadOnlyList<IncomeResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/incomes/{id:guid}", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetIncomeAsync(id, cancellationToken)))
            .WithName("GetIncomeById")
            .Produces<IncomeResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/incomes/{id:guid}/goal-allocations", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetIncomeGoalAllocationsAsync(id, cancellationToken)))
            .WithName("GetIncomeGoalAllocations")
            .Produces<IncomeGoalAllocationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/incomes", async (
                IncomeRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                var idempotencyKey = ReadOptionalHeader(context, LedgerHeaders.IdempotencyKey);
                var created = await client.CreateIncomeAsync(request, cancellationToken, idempotencyKey);
                context.Response.Headers[LedgerHeaders.IdempotentReplayed] =
                    created.Replayed ? "true" : "false";
                return Results.Created($"/api/v1/finance/incomes/{created.Value.Id}", created.Value);
            })
            .WithName("CreateIncome")
            .WithSummary("Create an income")
            .WithDescription(
                "Optional Idempotency-Key header (UUID generated by the client). Retrying the same key with " +
                "the same body returns 201 with the income created the first time and Idempotent-Replayed: true; " +
                "the same key with a different body returns 409 IDEMPOTENCY_KEY_REUSED. Without the header every " +
                "request creates a new income, as before.")
            .Produces<IncomeResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/incomes/{id:guid}", async (
                Guid id,
                IncomeRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.UpdateIncomeAsync(
                    id, request, cancellationToken, ReadOptionalHeader(context, LedgerHeaders.ExpectedUpdatedAt))))
            .WithName("UpdateIncome")
            .WithSummary("Update an income")
            .WithDescription(
                "Optional X-Expected-Updated-At header carrying the updatedAt the client last read. When the " +
                "income changed since then nothing is written and the answer is 409 STALE_VERSION with the " +
                "current income in the current property. Without the header the update is unconditional, as before.")
            .Produces<IncomeResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/incomes/{id:guid}", async (
                Guid id,
                HttpContext context,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteIncomeAsync(id, cancellationToken, ReadOptionalHeader(context, LedgerHeaders.ExpectedUpdatedAt));
                return Results.NoContent();
            })
            .WithName("DeleteIncome")
            .WithSummary("Delete an income")
            .WithDescription(
                "Optional X-Expected-Updated-At header carrying the updatedAt the client last read. When the " +
                "income changed since then nothing is deleted and the answer is 409 STALE_VERSION with the " +
                "current income in the current property. Without the header the delete is unconditional, as before.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/expenses", async (
                DateOnly? from,
                DateOnly? to,
                string? category,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetExpensesAsync(from, to, category, cancellationToken)))
            .WithName("GetExpenses")
            .Produces<IReadOnlyList<ExpenseResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/expenses/{id:guid}", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetExpenseAsync(id, cancellationToken)))
            .WithName("GetExpenseById")
            .Produces<ExpenseResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/expenses", async (
                ExpenseRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                BudgetAlertService budgetAlerts,
                CancellationToken cancellationToken) =>
            {
                var idempotencyKey = ReadOptionalHeader(context, LedgerHeaders.IdempotencyKey);
                var month = request.TransactionDate.ToString("yyyy-MM");
                var before = await client.GetMonthlyBudgetAsync(month, cancellationToken);
                var created = await client.CreateExpenseAsync(request, cancellationToken, idempotencyKey);
                context.Response.Headers[LedgerHeaders.IdempotentReplayed] =
                    created.Replayed ? "true" : "false";
                // A replay returns the expense created by an earlier request: the budget crossing was
                // already published then, so nothing is published again.
                if (!created.Replayed)
                {
                    var after = await client.GetMonthlyBudgetAsync(month, cancellationToken);
                    await budgetAlerts.PublishCrossingAsync(
                        AuthenticatedUser.GetId(context.User),
                        before,
                        after,
                        request.Category,
                        cancellationToken);
                }

                return Results.Created($"/api/v1/finance/expenses/{created.Value.Id}", created.Value);
            })
            .WithName("CreateExpense")
            .WithSummary("Create an expense")
            .WithDescription(
                "Optional Idempotency-Key header (UUID generated by the client). Retrying the same key with " +
                "the same body returns 201 with the expense created the first time and Idempotent-Replayed: true; " +
                "the same key with a different body returns 409 IDEMPOTENCY_KEY_REUSED. Without the header every " +
                "request creates a new expense, as before.")
            .Produces<ExpenseResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/expenses/{id:guid}", async (
                Guid id,
                ExpenseRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                BudgetAlertService budgetAlerts,
                CancellationToken cancellationToken) =>
            {
                var month = request.TransactionDate.ToString("yyyy-MM");
                var before = await client.GetMonthlyBudgetAsync(month, cancellationToken);
                var expense = await client.UpdateExpenseAsync(
                    id, request, cancellationToken, ReadOptionalHeader(context, LedgerHeaders.ExpectedUpdatedAt));
                var after = await client.GetMonthlyBudgetAsync(month, cancellationToken);
                await budgetAlerts.PublishCrossingAsync(
                    AuthenticatedUser.GetId(context.User),
                    before,
                    after,
                    request.Category,
                    cancellationToken);
                return Results.Ok(expense);
            })
            .WithName("UpdateExpense")
            .WithSummary("Update an expense")
            .WithDescription(
                "Optional X-Expected-Updated-At header carrying the updatedAt the client last read. When the " +
                "expense changed since then nothing is written and the answer is 409 STALE_VERSION with the " +
                "current expense in the current property. Without the header the update is unconditional, as before.")
            .Produces<ExpenseResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/expenses/{id:guid}", async (
                Guid id,
                HttpContext context,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteExpenseAsync(id, cancellationToken, ReadOptionalHeader(context, LedgerHeaders.ExpectedUpdatedAt));
                return Results.NoContent();
            })
            .WithName("DeleteExpense")
            .WithSummary("Delete an expense")
            .WithDescription(
                "Optional X-Expected-Updated-At header carrying the updatedAt the client last read. When the " +
                "expense changed since then nothing is deleted and the answer is 409 STALE_VERSION with the " +
                "current expense in the current property. Without the header the delete is unconditional, as before.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/transactions/{id:guid}/conversion", async (
                Guid id,
                TransactionConversionRequest request,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.ConvertTransactionAsync(id, request, cancellationToken)))
            .WithName("ConvertTransactionType")
            .WithSummary("Convert an income to an expense or vice versa")
            .WithDescription(
                "Converts the existing transaction in one Finance Service database transaction. " +
                "The successful response contains the new transaction ID. Amount must be at least " +
                "0.01 with at most 17 integer digits and 2 decimal places. Set category for EXPENSE " +
                "and send null for INCOME. Goal contribution snapshots and recurrence occurrence " +
                "metadata are preserved.")
            .Produces<TransactionConversionResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/recurring-transactions", async (
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetRecurringTransactionsAsync(cancellationToken)))
            .WithName("GetRecurringTransactions")
            .Produces<IReadOnlyList<RecurringTransactionResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/recurring-transactions", async (
                RecurringTransactionRequest request,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                var recurring = await client.CreateRecurringTransactionAsync(request, cancellationToken);
                return Results.Created(
                    $"/api/v1/finance/recurring-transactions/{recurring.Id}",
                    recurring);
            })
            .WithName("CreateRecurringTransaction")
            .Produces<RecurringTransactionResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/recurring-transactions/{id:guid}", async (
                Guid id,
                UpdateRecurringTransactionRequest request,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.UpdateRecurringTransactionAsync(id, request, cancellationToken)))
            .WithName("UpdateRecurringTransaction")
            .Produces<RecurringTransactionResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/recurring-transactions/{id:guid}", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteRecurringTransactionAsync(id, cancellationToken);
                return Results.NoContent();
            })
            .WithName("DeleteRecurringTransaction")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/budgets", async (
                string? month,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetMonthlyBudgetAsync(month, cancellationToken)))
            .WithName("GetMonthlyBudget")
            .Produces<MonthlyBudgetResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/budgets/{category}", async (
                string category,
                string month,
                BudgetRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                BudgetAlertService budgetAlerts,
                CancellationToken cancellationToken) =>
            {
                var before = await client.GetMonthlyBudgetAsync(month, cancellationToken);
                var after = await client.SetMonthlyBudgetAsync(
                    month,
                    category,
                    request,
                    cancellationToken);
                await budgetAlerts.PublishCrossingAsync(
                    AuthenticatedUser.GetId(context.User),
                    before,
                    after,
                    category,
                    cancellationToken);
                return Results.Ok(after);
            })
            .WithName("SetMonthlyBudget")
            .Produces<MonthlyBudgetResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/budgets/{category}", async (
                string category,
                string month,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.DeleteMonthlyBudgetAsync(
                    month,
                    category,
                    cancellationToken)))
            .WithName("DeleteMonthlyBudget")
            .Produces<MonthlyBudgetResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/goals", async (
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetFinancialGoalsAsync(cancellationToken)))
            .WithName("GetFinancialGoals")
            .Produces<IReadOnlyList<FinancialGoalResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/goals/{id:guid}", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetFinancialGoalAsync(id, cancellationToken)))
            .WithName("GetFinancialGoalById")
            .Produces<FinancialGoalResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/goals", async (
                FinancialGoalRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                GoalAlertService goalAlerts,
                CancellationToken cancellationToken) =>
            {
                var goal = await client.CreateFinancialGoalAsync(request, cancellationToken);
                await goalAlerts.PublishCurrentStateAsync(
                    AuthenticatedUser.GetId(context.User),
                    [goal],
                    cancellationToken);
                return Results.Created($"/api/v1/finance/goals/{goal.Id}", goal);
            })
            .WithName("CreateFinancialGoal")
            .Produces<FinancialGoalResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPut("/goals/{id:guid}", async (
                Guid id,
                FinancialGoalRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                GoalAlertService goalAlerts,
                CancellationToken cancellationToken) =>
            {
                var goal = await client.UpdateFinancialGoalAsync(id, request, cancellationToken);
                await goalAlerts.PublishCurrentStateAsync(
                    AuthenticatedUser.GetId(context.User),
                    [goal],
                    cancellationToken);
                return Results.Ok(goal);
            })
            .WithName("UpdateFinancialGoal")
            .Produces<FinancialGoalResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/goals/{id:guid}", async (
                Guid id,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteFinancialGoalAsync(id, cancellationToken);
                return Results.NoContent();
            })
            .WithName("DeleteFinancialGoal")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/goals/{goalId:guid}/contributions", async (
                Guid goalId,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetFinancialGoalContributionsAsync(
                    goalId,
                    cancellationToken)))
            .WithName("GetFinancialGoalContributions")
            .Produces<IReadOnlyList<FinancialGoalContributionResponse>>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapPost("/goals/{goalId:guid}/contributions", async (
                Guid goalId,
                FinancialGoalContributionRequest request,
                HttpContext context,
                IFinanceServiceClient client,
                GoalAlertService goalAlerts,
                CancellationToken cancellationToken) =>
            {
                var contribution = await client.CreateFinancialGoalContributionAsync(
                    goalId,
                    request,
                    cancellationToken);
                var goal = await client.GetFinancialGoalAsync(goalId, cancellationToken);
                await goalAlerts.PublishCurrentStateAsync(
                    AuthenticatedUser.GetId(context.User),
                    [goal],
                    cancellationToken);
                return Results.Created(
                    $"/api/v1/finance/goals/{goalId}/contributions/{contribution.Id}",
                    contribution);
            })
            .WithName("CreateFinancialGoalContribution")
            .Produces<FinancialGoalContributionResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapDelete("/goals/{goalId:guid}/contributions/{contributionId:guid}", async (
                Guid goalId,
                Guid contributionId,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
            {
                await client.DeleteFinancialGoalContributionAsync(
                    goalId,
                    contributionId,
                    cancellationToken);
                return Results.NoContent();
            })
            .WithName("DeleteFinancialGoalContribution")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        finance.MapGet("/projections/cash-flow", async (
                int? months,
                IFinanceServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetCashFlowProjectionAsync(months ?? 6, cancellationToken)))
            .WithName("GetCashFlowProjection")
            .Produces<CashFlowProjectionResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);

        return group;
    }

    private static string? ReadOptionalHeader(HttpContext context, string name)
    {
        if (!context.Request.Headers.TryGetValue(name, out var values))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(values.ToString()) ? null : values.ToString();
    }
}
