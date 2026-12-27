using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FinanceControl.Bff.Auth;
using FinanceControl.Bff.Clients.Debt;
using FinanceControl.Bff.Contracts.Auth;
using FinanceControl.Bff.Email;
using FinanceControl.Bff.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Endpoints;

public static class AuthEndpoints
{
    private const string CookiePath = "/api/v1/auth";
    private const string RegistrationMessage =
        "If a new account was created, check your email for confirmation instructions. " +
        "If you already have an account, sign in or recover access.";

    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/auth/register", Register).AllowAnonymous().RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .WithSummary("Register an account")
            .WithDescription(
                "Registration accepts an ASCII dot-atom local part and an ASCII fully qualified DNS-style domain " +
                "with at least two labels and a top-level domain of at least two letters or an xn-- punycode label. " +
                "Whitespace, malformed labels, single-label domains, and known special-use top-level domains " +
                "(arpa, example, internal, invalid, local, localhost, onion, test) are rejected before user lookup. " +
                "DNS or mailbox existence is not checked. " +
                "Password and Identity username validation run before the registration email lookup. Invalid " +
                "passwords or usernames receive the same HTTP 400 validation fields for new and existing " +
                "addresses; request-specific trace and correlation identifiers can differ. With a valid password " +
                "and email, an existing address and a newly created account receive the same HTTP 202 response " +
                "body. A newly created account and its confirmation-email request are persisted together. A " +
                "background worker delivers the email and retries transient failures; registration does not wait " +
                "for the provider. Existing accounts are unchanged and registration retries do not enqueue " +
                "duplicate email.")
            .Produces<RegistrationResponse>(202).ProducesValidationProblem().ProducesProblem(429);
        group.MapPost("/auth/login", Login).AllowAnonymous().RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .Produces<LoginResponse>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403);
        group.MapPost("/auth/mobile/login", MobileLogin).AllowAnonymous().RequireRateLimiting("auth-sensitive").WithTags("Mobile Auth")
            .Produces<MobileSessionResponse>().ProducesValidationProblem().ProducesProblem(401).ProducesProblem(403);
        group.MapPost("/auth/mobile/refresh", MobileRefresh).AllowAnonymous().RequireRateLimiting("auth-refresh").WithTags("Mobile Auth")
            .Produces<MobileSessionResponse>().ProducesValidationProblem().ProducesProblem(401);
        group.MapPost("/auth/mobile/logout", MobileLogout).AllowAnonymous().RequireRateLimiting("auth-refresh").WithTags("Mobile Auth")
            .Produces(204).ProducesValidationProblem();
        group.MapPost("/auth/refresh", Refresh).AllowAnonymous().RequireRateLimiting("auth-refresh").WithTags("Auth")
            .Produces<LoginResponse>().ProducesProblem(401);
        group.MapPost("/auth/confirm-email", ConfirmEmail).AllowAnonymous()
            .RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .Produces(204).ProducesValidationProblem().ProducesProblem(400);
        group.MapPost("/auth/confirm-email-change", ConfirmEmailChange).AllowAnonymous()
            .RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .WithDescription(
                "The new address follows the same strict email policy as registration. The encoded token is " +
                "cryptographically verified and bound to the user and normalized destination before checking " +
                "whether another account uses that address. Invalid or expired tokens, a mismatched destination, " +
                "and an occupied destination return the same generic HTTP 400 ProblemDetails. Rejected requests " +
                "do not change account or session state. A valid token and free destination update email and " +
                "username and revoke existing sessions.")
            .Produces(204).ProducesValidationProblem().ProducesProblem(400);
        group.MapPost("/auth/resend-confirmation", ResendConfirmation).AllowAnonymous()
            .RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .WithDescription(
                "Returns HTTP 202 for valid addresses whether an unconfirmed account exists or not. Confirmation " +
                "email requests for existing unconfirmed accounts are persisted and delivered asynchronously. " +
                "An active request is reused, and transient provider failures are retried by the background worker.")
            .Produces(202).ProducesValidationProblem();
        group.MapPost("/auth/forgot-password", ForgotPassword).AllowAnonymous()
            .RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .Produces(202).ProducesValidationProblem().ProducesProblem(503);
        group.MapPost("/auth/reset-password", ResetPassword).AllowAnonymous()
            .RequireRateLimiting("auth-sensitive").WithTags("Auth")
            .Produces(204).ProducesValidationProblem().ProducesProblem(400);
        group.MapPost("/auth/change-password", ChangePassword).WithTags("Auth")
            .Produces(204).ProducesValidationProblem().ProducesProblem(400);
        group.MapPost("/auth/logout", Logout).WithTags("Auth").Produces(204);
        group.MapGet("/auth/sessions", ListSessions).WithTags("Auth")
            .Produces<IReadOnlyList<SessionResponse>>();
        group.MapDelete("/auth/sessions/{sessionId:guid}", RevokeSession).WithTags("Auth")
            .Produces(204).ProducesProblem(404);
        return group;
    }

    private static async Task<IResult> Register(
        RegisterRequest request,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        ConfirmationEmailOutboxQueue emailOutboxQueue,
        CancellationToken cancellationToken)
    {
        var errors = ValidateRegistration(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var email = request.Email.Trim().ToLowerInvariant();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            DisplayName = request.DisplayName.Trim(),
            EmailConfirmed = false
        };

        var passwordErrors = await ValidatePasswordAsync(userManager, user, request.Password);
        if (passwordErrors.Count > 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["password"] = passwordErrors.Select(error => error.Description).ToArray()
            });
        }

        var userValidationErrors = await ValidateIdentityUserAsync(userManager, user);
        var nonDuplicateUserErrors = userValidationErrors
            .Where(error => !IsDuplicateIdentityError(error))
            .ToArray();
        if (nonDuplicateUserErrors.Length > 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["email"] = nonDuplicateUserErrors.Select(error => error.Description).ToArray()
            });
        }

        if (userValidationErrors.Any(IsDuplicateIdentityError))
        {
            return RegistrationAccepted(email);
        }

        if (await userManager.FindByEmailAsync(email) is not null)
        {
            return RegistrationAccepted(email);
        }

        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var result = await userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(IsDuplicateIdentityError))
            {
                return RegistrationAccepted(email);
            }

            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["password"] = result.Errors.Select(error => error.Description).ToArray()
            });
        }

        await emailOutboxQueue.EnqueueAsync(user.Id, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return RegistrationAccepted(email);
    }

    private static IResult RegistrationAccepted(string email) =>
        Results.Accepted(null, new RegistrationResponse(email, RegistrationMessage));

    internal static async Task<IReadOnlyList<IdentityError>> ValidateIdentityUserAsync(
        UserManager<ApplicationUser> userManager,
        ApplicationUser user)
    {
        var errors = new List<IdentityError>();
        foreach (var validator in userManager.UserValidators)
        {
            var result = await validator.ValidateAsync(userManager, user);
            if (!result.Succeeded) errors.AddRange(result.Errors);
        }

        return errors;
    }

    internal static bool IsDuplicateIdentityError(IdentityError error) =>
        error.Code is "DuplicateEmail" or "DuplicateUserName";

    private static async Task<IReadOnlyList<IdentityError>> ValidatePasswordAsync(
        UserManager<ApplicationUser> userManager,
        ApplicationUser user,
        string password)
    {
        var errors = new List<IdentityError>();
        foreach (var validator in userManager.PasswordValidators)
        {
            var result = await validator.ValidateAsync(userManager, user, password);
            if (!result.Succeeded) errors.AddRange(result.Errors);
        }

        return errors;
    }

    private static async Task<IResult> Login(
        LoginRequest request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        TokenService tokenService,
        RefreshTokenService refreshTokenService,
        LoginThrottle throttle,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = ValidateLogin(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        // Credentials first: a correct password is always accepted, however slow the account has become. Only the
        // failure is delayed, and that delay is the same whether or not the account exists, so neither the status
        // nor the wait is an oracle for existence.
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !await userManager.CheckPasswordAsync(user, request.Password))
        {
            // Registered before the wait: a try cancelled mid-wait or fired in a burst still counts, and the
            // failing try pays the delay it generated, so the eleventh wrong try already waits.
            await throttle.RegisterFailureAsync(request.Email);
            await DelayIfThrottledAsync(throttle, request.Email, timeProvider, cancellationToken);
            return Results.Problem(statusCode: 401, title: "Invalid credentials",
                detail: "The supplied email or password is invalid.");
        }

        await throttle.ResetAsync(request.Email);

        if (!user.EmailConfirmed)
        {
            return Results.Problem(statusCode: 403, title: "Email not confirmed",
                detail: "Confirm your email address before signing in.");
        }

        return await CreateSessionResponse(context, user, dbContext, tokenService,
            refreshTokenService, options.Value, timeProvider.GetUtcNow());
    }

    private static async Task<IResult> MobileLogin(
        MobileLoginRequest request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        TokenService tokenService,
        RefreshTokenService refreshTokenService,
        LoginThrottle throttle,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = ValidateMobileLogin(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        // Credentials first: a correct password is always accepted, however slow the account has become. Only the
        // failure is delayed, and that delay is the same whether or not the account exists, so neither the status
        // nor the wait is an oracle for existence.
        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is null || !await userManager.CheckPasswordAsync(user, request.Password))
        {
            // Registered before the wait: a try cancelled mid-wait or fired in a burst still counts, and the
            // failing try pays the delay it generated, so the eleventh wrong try already waits.
            await throttle.RegisterFailureAsync(request.Email);
            await DelayIfThrottledAsync(throttle, request.Email, timeProvider, cancellationToken);
            return Results.Problem(statusCode: 401, title: "Invalid credentials",
                detail: "The supplied email or password is invalid.");
        }

        await throttle.ResetAsync(request.Email);

        if (!user.EmailConfirmed)
            return Results.Problem(statusCode: 403, title: "Email not confirmed",
                detail: "Confirm your email address before signing in.");

        var now = timeProvider.GetUtcNow();
        var refresh = refreshTokenService.Create();
        var session = BuildSession(context, user, refresh, options.Value, now, Guid.NewGuid(),
            request.DeviceInstallationId.Trim(), FormatMobileDeviceName(request));
        dbContext.UserSessions.Add(session);
        await dbContext.SaveChangesAsync();
        return Results.Ok(CreateMobileSessionResponse(tokenService, user, session, refresh.Value));
    }

    private static async Task<IResult> MobileRefresh(
        MobileRefreshRequest request,
        HttpContext context,
        BffDbContext dbContext,
        TokenService tokenService,
        RefreshTokenService refreshTokenService,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider)
    {
        var errors = ValidateMobileRefresh(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var previous = await dbContext.UserSessions.Include(session => session.User)
            .SingleOrDefaultAsync(session => session.RefreshTokenHash == refreshTokenService.Hash(request.RefreshToken));
        var now = timeProvider.GetUtcNow();
        if (previous is null || !string.Equals(previous.DeviceInstallationId, request.DeviceInstallationId.Trim(), StringComparison.Ordinal))
            return InvalidRefreshToken();
        if (!previous.User.EmailConfirmed || previous.ExpiresAt <= now)
        {
            previous.RevokedAt = now;
            await dbContext.SaveChangesAsync();
            return InvalidRefreshToken();
        }
        if (previous.RevokedAt is not null)
        {
            await RevokeSessionFamilyAsync(previous.FamilyId, dbContext, now);
            return InvalidRefreshToken();
        }

        var refresh = refreshTokenService.Create();
        var next = BuildSession(context, previous.User, refresh, options.Value, now, previous.FamilyId,
            previous.DeviceInstallationId, previous.DeviceName);
        previous.RevokedAt = now;
        previous.LastUsedAt = now;
        previous.ReplacedBySessionId = next.Id;
        dbContext.UserSessions.Add(next);
        try
        {
            await dbContext.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return InvalidRefreshToken();
        }

        return Results.Ok(CreateMobileSessionResponse(tokenService, previous.User, next, refresh.Value));
    }

    private static async Task<IResult> MobileLogout(
        MobileRefreshRequest request,
        BffDbContext dbContext,
        RefreshTokenService refreshTokenService,
        TimeProvider timeProvider)
    {
        var errors = ValidateMobileRefresh(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var session = await dbContext.UserSessions.SingleOrDefaultAsync(candidate =>
            candidate.RefreshTokenHash == refreshTokenService.Hash(request.RefreshToken) &&
            candidate.DeviceInstallationId == request.DeviceInstallationId.Trim());
        if (session is not null)
        {
            await RevokeSessionFamilyAsync(session.FamilyId, dbContext, timeProvider.GetUtcNow());
        }
        return Results.NoContent();
    }

    private static async Task<IResult> Refresh(
        HttpContext context,
        BffDbContext dbContext,
        TokenService tokenService,
        RefreshTokenService refreshTokenService,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider)
    {
        if (!context.Request.Cookies.TryGetValue(options.Value.CookieName, out var rawToken) ||
            string.IsNullOrWhiteSpace(rawToken))
            return InvalidRefreshToken();

        var hash = refreshTokenService.Hash(rawToken);
        var previous = await dbContext.UserSessions.Include(session => session.User)
            .SingleOrDefaultAsync(session => session.RefreshTokenHash == hash);
        var now = timeProvider.GetUtcNow();
        if (previous is null) return InvalidRefreshToken();

        if (!previous.User.EmailConfirmed)
        {
            previous.RevokedAt = now;
            await dbContext.SaveChangesAsync();
            DeleteRefreshCookie(context, options.Value);
            return InvalidRefreshToken();
        }

        var fromReuseGrace = false;
        if (previous.RevokedAt is not null)
        {
            // UX-020: within the grace window, rotate the active successor forward for a lost Set-Cookie instead of revoking the family.
            var successor = await FindReuseGraceSuccessorAsync(previous, dbContext, options.Value, now);
            if (successor is null)
            {
                var activeFamilySessions = await dbContext.UserSessions
                    .Where(session => session.FamilyId == previous.FamilyId && session.RevokedAt == null)
                    .ToListAsync();
                foreach (var activeSession in activeFamilySessions) activeSession.RevokedAt = now;
                await dbContext.SaveChangesAsync();
                AuthSessionTelemetry.ReplayRevoked();
                DeleteRefreshCookie(context, options.Value);
                return InvalidRefreshToken();
            }
            previous = successor;
            fromReuseGrace = true;
        }

        if (previous.ExpiresAt <= now)
        {
            previous.RevokedAt = now;
            await dbContext.SaveChangesAsync();
            DeleteRefreshCookie(context, options.Value);
            return InvalidRefreshToken();
        }

        var refresh = refreshTokenService.Create();
        var next = BuildSession(context, previous.User, refresh, options.Value, now, previous.FamilyId);
        previous.RevokedAt = now;
        previous.LastUsedAt = now;
        previous.ReplacedBySessionId = next.Id;
        dbContext.UserSessions.Add(next);
        try
        {
            await dbContext.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            DeleteRefreshCookie(context, options.Value);
            return InvalidRefreshToken();
        }
        if (fromReuseGrace) AuthSessionTelemetry.GraceRotated();
        WriteRefreshCookie(context, options.Value, refresh.Value, next.ExpiresAt);
        return Results.Ok(CreateLoginResponse(tokenService, previous.User, next.Id));
    }

    private static async Task<UserSession?> FindReuseGraceSuccessorAsync(UserSession previous, BffDbContext dbContext,
        AuthSessionOptions options, DateTimeOffset now)
    {
        var grace = TimeSpan.FromSeconds(options.RefreshReuseGraceSeconds);
        // An expired predecessor never gets grace; it falls back to today's revoke-family path.
        if (grace <= TimeSpan.Zero || previous.ExpiresAt <= now || previous.DeviceInstallationId is not null ||
            previous.ReplacedBySessionId is not Guid successorId) return null;

        // Cookie (web) sessions only: mobile refresh keeps its own family policy.
        var current = await dbContext.UserSessions.Include(session => session.User).SingleOrDefaultAsync(session =>
            session.Id == successorId && session.FamilyId == previous.FamilyId && session.UserId == previous.UserId &&
            session.RevokedAt == null && session.ExpiresAt > now && session.DeviceInstallationId == null);
        if (current is null || now < current.CreatedAt || now - current.CreatedAt > grace) return null;

        // Only the immediate predecessor of the family's most recent active session is tolerated.
        var hasNewerActiveSession = await dbContext.UserSessions.AnyAsync(session =>
            session.FamilyId == previous.FamilyId && session.RevokedAt == null && session.CreatedAt > current.CreatedAt);
        return hasNewerActiveSession ? null : current;
    }

    private static async Task<IResult> ConfirmEmail(
        ConfirmEmailRequest request,
        UserManager<ApplicationUser> userManager)
    {
        var errors = ValidateTokenRequest(request.UserId, request.Token);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByIdAsync(request.UserId.ToString());
        if (user is null || !EmailTokenCodec.TryDecode(request.Token, out var token))
            return InvalidEmailToken();

        if (user.EmailConfirmed) return Results.NoContent();

        var result = await userManager.ConfirmEmailAsync(user, token);
        return result.Succeeded ? Results.NoContent() : InvalidEmailToken();
    }

    private static async Task<IResult> ResendConfirmation(
        EmailRequest request,
        UserManager<ApplicationUser> userManager,
        ConfirmationEmailOutboxQueue emailOutboxQueue,
        CancellationToken cancellationToken)
    {
        var errors = ValidateEmail(request.Email);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is not null && !user.EmailConfirmed)
        {
            await emailOutboxQueue.EnqueueAsync(user.Id, cancellationToken);
        }

        return Results.Accepted();
    }

    private static async Task<IResult> ConfirmEmailChange(
        ConfirmEmailChangeRequest request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        IDebtServiceClient debtServiceClient,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = ValidateTokenRequest(request.UserId, request.Token);
        foreach (var error in ValidateRoutableEmail(request.NewEmail, "newEmail"))
            errors[error.Key] = error.Value;
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByIdAsync(request.UserId.ToString());
        if (user is null || !EmailTokenCodec.TryDecode(request.Token, out var token))
            return InvalidEmailToken();

        var normalizedEmail = request.NewEmail.Trim().ToLowerInvariant();
        var tokenIsValid = await userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.ChangeEmailTokenProvider,
            UserManager<ApplicationUser>.GetChangeEmailTokenPurpose(normalizedEmail),
            token);
        if (!tokenIsValid) return InvalidEmailToken();

        var existingUser = await userManager.FindByEmailAsync(normalizedEmail);
        if (existingUser is not null && existingUser.Id != user.Id)
        {
            return InvalidEmailToken();
        }

        var candidate = new ApplicationUser
        {
            Id = user.Id,
            UserName = normalizedEmail,
            Email = normalizedEmail
        };
        var userValidationErrors = await ValidateIdentityUserAsync(userManager, candidate);
        var nonDuplicateUserErrors = userValidationErrors
            .Where(error => !IsDuplicateIdentityError(error))
            .ToArray();
        if (nonDuplicateUserErrors.Length > 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["newEmail"] = nonDuplicateUserErrors.Select(error => error.Description).ToArray()
            });
        }

        if (userValidationErrors.Any(IsDuplicateIdentityError))
        {
            return InvalidEmailToken();
        }

        if (!string.Equals(user.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase))
        {
            var originalUserName = user.UserName;
            user.UserName = normalizedEmail;
            var emailResult = await userManager.ChangeEmailAsync(user, normalizedEmail, token);
            if (!emailResult.Succeeded)
            {
                user.UserName = originalUserName;
                return InvalidEmailToken();
            }
        }
        else if (!string.Equals(user.UserName, normalizedEmail, StringComparison.OrdinalIgnoreCase))
        {
            var userNameResult = await userManager.SetUserNameAsync(user, normalizedEmail);
            if (!userNameResult.Succeeded) return IdentityFailure(userNameResult);
        }

        await debtServiceClient.UpdateUserSnapshotAsync(
            new UserSnapshotRequest(user.Id, user.DisplayName, user.Email!),
            cancellationToken);

        await RevokeAllSessionsAsync(user.Id, dbContext, timeProvider.GetUtcNow());
        DeleteRefreshCookie(context, options.Value);
        return Results.NoContent();
    }

    private static async Task<IResult> ForgotPassword(
        EmailRequest request,
        UserManager<ApplicationUser> userManager,
        IApplicationEmailSender emailSender,
        EmailLinkFactory linkFactory,
        CancellationToken cancellationToken)
    {
        var errors = ValidateEmail(request.Email);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByEmailAsync(request.Email.Trim());
        if (user is not null && user.EmailConfirmed)
        {
            var rawToken = await userManager.GeneratePasswordResetTokenAsync(user);
            var token = EmailTokenCodec.Encode(rawToken);
            var link = linkFactory.CreatePasswordResetLink(user.Id, token);
            await emailSender.SendAsync(
                user.Email!,
                user.DisplayName,
                "Redefina sua senha | Finance Control",
                AuthEmailTemplates.PasswordReset(user.DisplayName, link),
                cancellationToken);
        }

        return Results.Accepted();
    }

    private static async Task<IResult> ResetPassword(
        ResetPasswordRequest request,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        TimeProvider timeProvider)
    {
        var errors = ValidatePasswordTokenRequest(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByIdAsync(request.UserId.ToString());
        if (user is null || !EmailTokenCodec.TryDecode(request.Token, out var token))
            return InvalidEmailToken();

        var result = await userManager.ResetPasswordAsync(user, token, request.NewPassword);
        if (!result.Succeeded)
        {
            return IdentityFailure(result);
        }

        await RevokeAllSessionsAsync(user.Id, dbContext, timeProvider.GetUtcNow());
        return Results.NoContent();
    }

    private static async Task<IResult> ChangePassword(
        ChangePasswordRequest request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        BffDbContext dbContext,
        IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider)
    {
        var errors = ValidatePasswordChange(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var user = await userManager.FindByIdAsync(GetUserId(context.User).ToString());
        if (user is null)
            return Results.Problem(statusCode: 400, title: "Unable to change password",
                detail: "The authenticated account could not be found.");

        var result = await userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            return IdentityFailure(result);
        }

        await RevokeAllSessionsAsync(user.Id, dbContext, timeProvider.GetUtcNow());
        DeleteRefreshCookie(context, options.Value);
        return Results.NoContent();
    }

    private static async Task<IResult> Logout(HttpContext context, BffDbContext dbContext,
        RefreshTokenService refreshTokenService, IOptions<AuthSessionOptions> options,
        TimeProvider timeProvider)
    {
        if (context.Request.Cookies.TryGetValue(options.Value.CookieName, out var rawToken))
        {
            var hash = refreshTokenService.Hash(rawToken);
            var userId = GetUserId(context.User);
            var session = await dbContext.UserSessions.SingleOrDefaultAsync(candidate =>
                candidate.UserId == userId && candidate.RefreshTokenHash == hash);
            if (session is not null && session.RevokedAt is null)
            {
                session.RevokedAt = timeProvider.GetUtcNow();
                await dbContext.SaveChangesAsync();
            }
        }
        DeleteRefreshCookie(context, options.Value);
        return Results.NoContent();
    }

    private static async Task<IResult> ListSessions(HttpContext context, BffDbContext dbContext,
        TimeProvider timeProvider)
    {
        var userId = GetUserId(context.User);
        var currentId = GetSessionId(context.User);
        var now = timeProvider.GetUtcNow();
        var sessions = await dbContext.UserSessions.AsNoTracking()
            .Where(session => session.UserId == userId && session.RevokedAt == null && session.ExpiresAt > now)
            .OrderByDescending(session => session.LastUsedAt)
            .Select(session => new SessionResponse(session.Id, session.DeviceName, session.IpAddress,
                session.CreatedAt, session.LastUsedAt, session.ExpiresAt, session.Id == currentId))
            .ToListAsync();
        return Results.Ok(sessions);
    }

    private static async Task<IResult> RevokeSession(Guid sessionId, HttpContext context,
        BffDbContext dbContext, TimeProvider timeProvider)
    {
        var userId = GetUserId(context.User);
        var session = await dbContext.UserSessions.SingleOrDefaultAsync(candidate =>
            candidate.Id == sessionId && candidate.UserId == userId && candidate.RevokedAt == null);
        if (session is null)
            return Results.Problem(statusCode: 404, title: "Session not found",
                detail: "The requested active session does not exist.");
        session.RevokedAt = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> CreateSessionResponse(HttpContext context, ApplicationUser user,
        BffDbContext dbContext, TokenService tokenService, RefreshTokenService refreshTokenService,
        AuthSessionOptions options, DateTimeOffset now)
    {
        var refresh = refreshTokenService.Create();
        var session = BuildSession(context, user, refresh, options, now, Guid.NewGuid());
        dbContext.UserSessions.Add(session);
        await dbContext.SaveChangesAsync();
        WriteRefreshCookie(context, options, refresh.Value, session.ExpiresAt);
        return Results.Ok(CreateLoginResponse(tokenService, user, session.Id));
    }

    private static UserSession BuildSession(HttpContext context, ApplicationUser user,
        RefreshToken refresh, AuthSessionOptions options, DateTimeOffset now, Guid familyId,
        string? deviceInstallationId = null, string? deviceName = null) => new()
        {
            Id = Guid.NewGuid(),
            FamilyId = familyId,
            UserId = user.Id,
            User = user,
            RefreshTokenHash = refresh.Hash,
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = now.AddDays(options.RefreshTokenDays),
            DeviceName = deviceName ?? GetDeviceName(context.Request.Headers.UserAgent.ToString()),
            DeviceInstallationId = deviceInstallationId,
            IpAddress = Truncate(context.Connection.RemoteIpAddress?.ToString(), 64, null)
        };

    private static LoginResponse CreateLoginResponse(TokenService tokenService, ApplicationUser user, Guid sessionId)
    {
        var access = tokenService.CreateToken(user.Id, user.Email!, sessionId);
        return new LoginResponse(access.Value, "Bearer", access.ExpiresAt,
            new AuthUserResponse(user.Id, user.Email!, user.DisplayName));
    }

    private static MobileSessionResponse CreateMobileSessionResponse(TokenService tokenService,
        ApplicationUser user, UserSession session, string refreshToken)
    {
        var access = tokenService.CreateToken(user.Id, user.Email!, session.Id);
        return new MobileSessionResponse(access.Value, refreshToken, "Bearer", access.ExpiresAt,
            session.DeviceInstallationId!, new AuthUserResponse(user.Id, user.Email!, user.DisplayName));
    }

    private static async Task RevokeSessionFamilyAsync(Guid familyId, BffDbContext dbContext,
        DateTimeOffset revokedAt)
    {
        var activeSessions = await dbContext.UserSessions
            .Where(session => session.FamilyId == familyId && session.RevokedAt == null)
            .ToListAsync();
        foreach (var session in activeSessions) session.RevokedAt = revokedAt;
        await dbContext.SaveChangesAsync();
    }

    private static void WriteRefreshCookie(HttpContext context, AuthSessionOptions options,
        string value, DateTimeOffset expiresAt) => context.Response.Cookies.Append(options.CookieName, value,
        new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = CookiePath,
            Expires = expiresAt,
            IsEssential = true
        });

    private static void DeleteRefreshCookie(HttpContext context, AuthSessionOptions options) =>
        context.Response.Cookies.Delete(options.CookieName,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = CookiePath
            });

    private static IResult InvalidRefreshToken() => Results.Problem(statusCode: 401,
        title: "Invalid session", detail: "The refresh session is missing, expired, revoked, or invalid.");

    private static IResult InvalidEmailToken() => Results.Problem(statusCode: 400,
        title: "Invalid or expired link",
        detail: "The supplied security link is invalid, has expired, or has already been used.");

    private static IResult IdentityFailure(IdentityResult result) =>
        Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["password"] = result.Errors.Select(error => error.Description).ToArray()
        });

    private static async Task RevokeAllSessionsAsync(
        Guid userId,
        BffDbContext dbContext,
        DateTimeOffset revokedAt)
    {
        var sessions = await dbContext.UserSessions
            .Where(session => session.UserId == userId && session.RevokedAt == null)
            .ToListAsync();
        foreach (var session in sessions) session.RevokedAt = revokedAt;
        await dbContext.SaveChangesAsync();
    }

    private static Guid GetUserId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(JwtRegisteredClaimNames.Sub)!);
    private static Guid GetSessionId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(JwtRegisteredClaimNames.Sid)!);

    private static Dictionary<string, string[]> ValidateMobileLogin(MobileLoginRequest request)
    {
        var errors = ValidateLogin(new LoginRequest(request.Email, request.Password));
        if (!Guid.TryParse(request.DeviceInstallationId, out _))
            errors["deviceInstallationId"] = ["Device installation id must be a UUID."];
        if (string.IsNullOrWhiteSpace(request.DeviceName) || request.DeviceName.Trim().Length > 120)
            errors["deviceName"] = ["Device name is required and must contain at most 120 characters."];
        if (!string.Equals(request.Platform, "android", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Platform, "ios", StringComparison.OrdinalIgnoreCase))
            errors["platform"] = ["Platform must be android or ios."];
        if (string.IsNullOrWhiteSpace(request.AppVersion) || request.AppVersion.Trim().Length > 40)
            errors["appVersion"] = ["App version is required and must contain at most 40 characters."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidateMobileRefresh(MobileRefreshRequest request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(request.RefreshToken)) errors["refreshToken"] = ["Refresh token is required."];
        if (!Guid.TryParse(request.DeviceInstallationId, out _))
            errors["deviceInstallationId"] = ["Device installation id must be a UUID."];
        return errors;
    }

    private static string FormatMobileDeviceName(MobileLoginRequest request) =>
        $"{request.DeviceName.Trim()} · {request.Platform.Trim().ToLowerInvariant()} {request.AppVersion.Trim()}";

    // Slows a failing answer without holding a thread and without changing the answer itself: same 401, same
    // body, whether the account exists or not. Awaiting the delay releases the thread for other requests.
    // Called after the failure is registered, so the wait read here is the one this failing try generated.
    private static Task DelayIfThrottledAsync(LoginThrottle throttle, string email, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var seconds = throttle.DelayFor(email);
        return seconds > 0
            ? Task.Delay(TimeSpan.FromSeconds(seconds), timeProvider, cancellationToken)
            : Task.CompletedTask;
    }

    private static Dictionary<string, string[]> ValidateLogin(LoginRequest request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(request.Email)) errors["email"] = ["Email is required."];
        else if (!new EmailAddressAttribute().IsValid(request.Email)) errors["email"] = ["Email must be valid."];
        if (string.IsNullOrWhiteSpace(request.Password)) errors["password"] = ["Password is required."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidateRegistration(RegisterRequest request)
    {
        var errors = ValidateLogin(new LoginRequest(request.Email, request.Password));
        foreach (var error in ValidateRoutableEmail(request.Email, "email"))
            errors[error.Key] = error.Value;
        if (string.IsNullOrWhiteSpace(request.DisplayName)) errors["displayName"] = ["Display name is required."];
        else if (request.DisplayName.Trim().Length > 120) errors["displayName"] = ["Display name must contain at most 120 characters."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidateRoutableEmail(string? email, string fieldName)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(email)) errors[fieldName] = ["Email is required."];
        else if (!EmailAddressPolicy.IsValid(email)) errors[fieldName] = ["Email must be valid."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidateEmail(string email)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(email)) errors["email"] = ["Email is required."];
        else if (!new EmailAddressAttribute().IsValid(email)) errors["email"] = ["Email must be valid."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidateTokenRequest(Guid userId, string token)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (userId == Guid.Empty) errors["userId"] = ["User id is required."];
        if (string.IsNullOrWhiteSpace(token)) errors["token"] = ["Token is required."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidatePasswordTokenRequest(ResetPasswordRequest request)
    {
        var errors = ValidateTokenRequest(request.UserId, request.Token);
        if (string.IsNullOrWhiteSpace(request.NewPassword))
            errors["newPassword"] = ["New password is required."];
        return errors;
    }

    private static Dictionary<string, string[]> ValidatePasswordChange(ChangePasswordRequest request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(request.CurrentPassword))
            errors["currentPassword"] = ["Current password is required."];
        if (string.IsNullOrWhiteSpace(request.NewPassword))
            errors["newPassword"] = ["New password is required."];
        if (!string.IsNullOrWhiteSpace(request.CurrentPassword) &&
            string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
            errors["newPassword"] = ["New password must be different from the current password."];
        return errors;
    }

    private static string? Truncate(string? value, int length, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return value.Length <= length ? value : value[..length];
    }

    private static string GetDeviceName(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return "Dispositivo desconhecido";

        var browser = userAgent.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ? "Microsoft Edge"
            : userAgent.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ? "Firefox"
            : userAgent.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ? "Chrome"
            : userAgent.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
            : "Navegador";
        var operatingSystem = userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
            : userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
              userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iOS"
            : userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
            : userAgent.Contains("Mac OS", StringComparison.OrdinalIgnoreCase) ? "macOS"
            : userAgent.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux"
            : "dispositivo desconhecido";

        return $"{browser} no {operatingSystem}";
    }
}
