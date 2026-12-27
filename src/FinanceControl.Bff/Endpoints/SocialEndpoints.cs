using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Notifications;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FinanceControl.Bff.Endpoints;

public static class SocialEndpoints
{
    public const string FriendRequestsRateLimitPolicy = "friend-requests";
    // P6-7/§7, with the QA Release finding A1: two fixed-window buckets per authenticated account (JWT "sub"),
    // never the IP or a forwarding header. The attempts bucket is wide and covers every well-formed request
    // (including missing targets); the creations bucket is narrow and only consumed when the request is about to
    // be created in the debt-service (existing target, not self). Declared here and overridable in configuration
    // (RateLimiting:FriendRequestsPermitLimit / FriendRequestsWindowSeconds for creations,
    // RateLimiting:FriendRequestsAttemptsPermitLimit / FriendRequestsAttemptsWindowSeconds for attempts).
    public const int FriendRequestsPermitLimit = 10;
    public const int FriendRequestsWindowSeconds = 60;
    public const int FriendRequestsAttemptsPermitLimit = 60;
    public const int FriendRequestsAttemptsWindowSeconds = 60;

    public static RouteGroupBuilder MapSocialEndpoints(this RouteGroupBuilder group)
    {
        MapFriends(group);
        MapGroups(group);
        return group;
    }

    private static void MapFriends(RouteGroupBuilder group)
    {
        var friends = group.MapGroup("/friends").WithTags("Friends").RequireAuthorization();

        friends.MapGet("/", async (IDebtServiceClient client, CancellationToken cancellationToken) =>
                Results.Ok(await client.GetFriendsAsync(cancellationToken)))
            .Produces<IReadOnlyList<FriendResponse>>();

        friends.MapGet("/requests/incoming", async (
                IDebtServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetIncomingFriendRequestsAsync(cancellationToken)))
            .Produces<IReadOnlyList<FriendshipResponse>>();

        friends.MapGet("/requests/outgoing", async (
                IDebtServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetOutgoingFriendRequestsAsync(cancellationToken)))
            .Produces<IReadOnlyList<FriendshipResponse>>();

        // P6 (CRITERIOS-P6-FRIENDS-REQUESTS-20261227.md + ADENDA-P6-CRITERIOS-VALIDACAO-ESPACOS-20261227.md),
        // family A: one neutral answer for every request whose trimmed email is well formed, whether the target
        // exists, is the requester, or the relationship already exists. Surrounding spaces are normalised (Trim)
        // as before; inner spaces are invalid. The request is only created when the target exists and the pair
        // has no live relationship; the target is notified only then. Validation runs before any lookup, so the
        // answer never depends on a lookup; the debt-service round trip (and any failure it raises) happens only
        // for an existing target.
        friends.MapPost("/requests", async (
                SendFriendRequest request,
                HttpContext context,
                UserManager<ApplicationUser> userManager,
                IDebtServiceClient client,
                NotificationService notifications,
                FriendRequestsLimiter limiter,
                CancellationToken cancellationToken) =>
            {
                // ADENDA P6-3 §2: surrounding spaces are normalised before validation, so a pasted
                // " demo@test.local " still invites (202 and the request is created); an inner space stays invalid.
                // A body without the property ({}) or with it null ({"email": null}) is an empty email (400
                // "Email is required."), as the base answered with string.IsNullOrWhiteSpace; never a 500.
                var email = request.Email?.Trim() ?? string.Empty;
                if (email.Length == 0)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["email"] = ["Email is required."]
                    });
                }

                if (!IsWellFormedEmail(email))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["email"] = ["Email must be valid."]
                    });
                }

                // QA finding A1: the wide attempts bucket is consumed by every well-formed attempt, after the
                // syntax validation (malformed input never reaches it) and before any lookup or debt-service call,
                // so a missing target costs an attempt but never a creation; the narrow creations bucket is only
                // reached when the request is about to be handed to the debt-service. Both 429 answers are the
                // same neutral ProblemDetails, each with Retry-After equal to its own declared window.
                var partitionKey = FriendRequestsLimiter.PartitionKey(context);
                using var attemptLease = limiter.TryAcquireAttempt(partitionKey);
                if (attemptLease is null)
                {
                    return TooManyRequests(context, limiter.AttemptsWindowSeconds);
                }

                var requester = await UserEndpoints.FindCurrentAsync(context.User, userManager);
                var target = await userManager.FindByEmailAsync(email);
                if (target is null || target.Id == requester.Id)
                {
                    return Results.Accepted();
                }

                // QA finding A1: a creation is counted only here, right before the debt-service call.
                using var creationLease = limiter.TryAcquireCreation(partitionKey);
                if (creationLease is null)
                {
                    return TooManyRequests(context, limiter.WindowSeconds);
                }

                try
                {
                    await client.CreateFriendRequestAsync(
                        new CreateFriendRequest(
                            target.Id,
                            requester.DisplayName,
                            requester.Email!,
                            target.DisplayName,
                            target.Email!),
                        cancellationToken);
                }
                catch (DebtServiceException exception) when (
                    exception.Failure == DebtServiceFailure.Rejected &&
                    exception.UpstreamStatusCode is StatusCodes.Status409Conflict or StatusCodes.Status404NotFound)
                {
                    // The pair already has a friendship or a live request (409), or the directory no longer knows
                    // the account (404). Both are the same neutral answer as a missing target: the state of the
                    // relationship and the later deletion of an account are not observable here.
                    return Results.Accepted();
                }

                await notifications.PublishAsync(
                    [target.Id],
                    NotificationType.FriendRequest,
                    "Novo pedido de amizade",
                    $"{requester.DisplayName} enviou um pedido de amizade.",
                    "/social",
                    cancellationToken);
                return Results.Accepted();
            })
            .Produces(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        friends.MapPost("/requests/{requestId:guid}/accept", async (
                Guid requestId,
                HttpContext context,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var accepted = await client.AcceptFriendRequestAsync(requestId, cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    accepted.RequesterUserId == actorUserId ? [] : [accepted.RequesterUserId],
                    NotificationType.FriendAccepted,
                    "Pedido de amizade aceito",
                    $"{accepted.AddresseeDisplayName} aceitou seu pedido de amizade.",
                    "/social",
                    cancellationToken);
                return Results.Ok(accepted);
            })
            .Produces<FriendshipResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        friends.MapPost("/requests/{requestId:guid}/reject", async (
                Guid requestId,
                HttpContext context,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var rejected = await client.RejectFriendRequestAsync(requestId, cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    rejected.RequesterUserId == actorUserId ? [] : [rejected.RequesterUserId],
                    NotificationType.FriendRejected,
                    "Pedido de amizade recusado",
                    $"{rejected.AddresseeDisplayName} recusou seu pedido de amizade.",
                    "/social",
                    cancellationToken);
                return Results.Ok(rejected);
            })
            .Produces<FriendshipResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        friends.MapDelete("/{friendUserId:guid}", async (
                Guid friendUserId,
                HttpContext context,
                UserManager<ApplicationUser> userManager,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var currentUser = await UserEndpoints.FindCurrentAsync(context.User, userManager);
                await client.RemoveFriendAsync(friendUserId, cancellationToken);
                await notifications.PublishAsync(
                    [friendUserId],
                    NotificationType.FriendRemoved,
                    "Amizade removida",
                    $"{currentUser.DisplayName} removeu a amizade.",
                    "/social",
                    cancellationToken);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static void MapGroups(RouteGroupBuilder group)
    {
        var groups = group.MapGroup("/groups").WithTags("Groups").RequireAuthorization();

        groups.MapGet("/", async (IDebtServiceClient client, CancellationToken cancellationToken) =>
                Results.Ok(await client.GetGroupsAsync(cancellationToken)))
            .Produces<IReadOnlyList<GroupResponse>>();

        groups.MapGet("/{groupId:guid}", async (
                Guid groupId,
                IDebtServiceClient client,
                CancellationToken cancellationToken) =>
                Results.Ok(await client.GetGroupAsync(groupId, cancellationToken)))
            .Produces<GroupResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        groups.MapPost("/", async (
                CreateGroupRequest request,
                HttpContext context,
                UserManager<ApplicationUser> userManager,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var owner = await UserEndpoints.FindCurrentAsync(context.User, userManager);
                var memberIds = (request.MemberUserIds ?? [])
                    .Where(id => id != owner.Id)
                    .Distinct()
                    .ToList();
                var members = await userManager.Users
                    .Where(user => memberIds.Contains(user.Id))
                    .ToListAsync(cancellationToken);
                if (members.Count != memberIds.Count)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["memberUserIds"] = ["One or more users do not exist."]
                    });
                }

                var created = await client.CreateGroupAsync(
                    new CreateGroupServiceRequest(
                        request.Name,
                        request.Description,
                        ToSnapshot(owner),
                        members.Select(ToSnapshot).ToList()),
                    cancellationToken);
                await notifications.PublishAsync(
                    memberIds,
                    NotificationType.GroupCreated,
                    "Você entrou em um grupo",
                    $"{owner.DisplayName} adicionou você ao grupo {created.Name}.",
                    "/social",
                    cancellationToken);
                return Results.Created($"/api/v1/groups/{created.Id}", created);
            })
            .Produces<GroupResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        groups.MapPut("/{groupId:guid}", async (
                Guid groupId,
                HttpContext context,
                UpdateGroupRequest request,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var updated = await client.UpdateGroupAsync(groupId, request, cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    updated.Members.Select(member => member.UserId).Where(id => id != actorUserId),
                    NotificationType.GroupUpdated,
                    "Grupo atualizado",
                    $"O grupo {updated.Name} foi atualizado.",
                    "/social",
                    cancellationToken);
                return Results.Ok(updated);
            })
            .Produces<GroupResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        groups.MapPost("/{groupId:guid}/members", async (
                Guid groupId,
                AddGroupMemberRequest request,
                HttpContext context,
                UserManager<ApplicationUser> userManager,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var user = await userManager.FindByIdAsync(request.UserId.ToString());
                if (user is null)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["userId"] = ["The user does not exist."]
                    });
                }

                var updated = await client.AddGroupMemberAsync(
                    groupId,
                    new AddGroupMemberServiceRequest(ToSnapshot(user)),
                    cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    updated.Members.Select(member => member.UserId).Where(id => id != actorUserId),
                    NotificationType.GroupMemberAdded,
                    "Novo participante no grupo",
                    $"{user.DisplayName} entrou no grupo {updated.Name}.",
                    "/social",
                    cancellationToken);
                return Results.Ok(updated);
            })
            .Produces<GroupResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        groups.MapDelete("/{groupId:guid}/members/{memberUserId:guid}", async (
                Guid groupId,
                Guid memberUserId,
                HttpContext context,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var groupBeforeRemoval = await client.GetGroupAsync(groupId, cancellationToken);
                await client.RemoveGroupMemberAsync(groupId, memberUserId, cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    groupBeforeRemoval.Members
                        .Select(member => member.UserId)
                        .Where(id => id != actorUserId),
                    NotificationType.GroupMemberRemoved,
                    "Participante removido",
                    $"A composição do grupo {groupBeforeRemoval.Name} foi alterada.",
                    "/social",
                    cancellationToken);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent);

        groups.MapDelete("/{groupId:guid}", async (
                Guid groupId,
                HttpContext context,
                IDebtServiceClient client,
                NotificationService notifications,
                CancellationToken cancellationToken) =>
            {
                var groupBeforeDeletion = await client.GetGroupAsync(groupId, cancellationToken);
                await client.DeleteGroupAsync(groupId, cancellationToken);
                var actorUserId = AuthenticatedUser.GetId(context.User);
                await notifications.PublishAsync(
                    groupBeforeDeletion.Members
                        .Select(member => member.UserId)
                        .Where(id => id != actorUserId),
                    NotificationType.GroupDeleted,
                    "Grupo excluído",
                    $"O grupo {groupBeforeDeletion.Name} foi excluído.",
                    "/social",
                    cancellationToken);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent);
    }

    private static UserSnapshotRequest ToSnapshot(ApplicationUser user) =>
        new(user.Id, user.DisplayName, user.Email!);

    // P6-3 (with the addendum), QA Release finding A2: the registration policy's syntax rules (local part,
    // domain labels: at least two, each 1-63 characters starting and ending in a letter or digit, punycode
    // validated) applied to the trimmed email before any lookup, so an address with an invalid label is refused
    // here (400, identical for a real and a made-up address) instead of reaching the debt-service and coming back
    // as a distinguishable upstream 400. The reserved top-level domains (test, local, example, ...) are the one
    // rule deliberately not inherited: they refuse well-formed addresses that simply do not belong to an account.
    private static bool IsWellFormedEmail(string email) =>
        EmailAddressPolicy.IsValid(email, allowReservedTopLevelDomains: true);

    // P6-7 / §7: a non-positive number in any of the four keys fails at startup instead of disabling a bucket
    // silently. Called right after the host is built, so configuration added by tests or the environment counts.
    public static void ValidateFriendRequestsLimiter(IConfiguration configuration)
    {
        var keys = new (string Key, int Default)[]
        {
            ("RateLimiting:FriendRequestsPermitLimit", FriendRequestsPermitLimit),
            ("RateLimiting:FriendRequestsWindowSeconds", FriendRequestsWindowSeconds),
            ("RateLimiting:FriendRequestsAttemptsPermitLimit", FriendRequestsAttemptsPermitLimit),
            ("RateLimiting:FriendRequestsAttemptsWindowSeconds", FriendRequestsAttemptsWindowSeconds)
        };
        foreach (var (key, defaultValue) in keys)
        {
            if (configuration.GetValue(key, defaultValue) < 1)
            {
                throw new InvalidOperationException($"{key} must be greater than zero.");
            }
        }
    }

    private static IResult TooManyRequests(HttpContext context, int windowSeconds)
    {
        context.Response.Headers.RetryAfter = windowSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Too many requests",
            detail: "Too many requests were made. Try again shortly.");
    }
}
