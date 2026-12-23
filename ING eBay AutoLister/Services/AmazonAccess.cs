using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ING_eBay_AutoLister.Services;

// ── Whose Amazon account this is ──────────────────────────────────────────────────────────────
//
// The hosted deployment holds ONE Amazon seller connection: the owner's, from the server's own
// environment. Every signed-in user reaches the same AmazonService, so before this file existed a
// stranger who signed up could call /api/amazon/offer and create a listing on the owner's seller
// account the moment production consent was recorded. Nothing about the per-user eBay machinery
// covered it, because there is nothing per-user about this connection.
//
// So on the hosted build the routes that WRITE to that account, or read things private to it, answer
// one user id and nobody else. The id is configuration (Credentials:AmazonOwnerUserId), not a column
// a request could change, and when it is unset the answer is "nobody" rather than "everybody".
//
// The desktop build is one person on their own machine with their own credentials. It is unchanged.

/// <summary>Which build this is, and who on a hosted one the Amazon seller account belongs to.</summary>
/// <param name="Hosted">True on the hosted build. False means the desktop app: no users, no gate.</param>
/// <param name="OwnerUserId">The configured owner's user id as written, or empty when unset.</param>
public sealed record AmazonAccessOptions(bool Hosted, string OwnerUserId)
{
    /// <summary>The setting. As an environment variable: <c>Credentials__AmazonOwnerUserId</c>.</summary>
    public const string OwnerSetting = "Credentials:AmazonOwnerUserId";

    public static AmazonAccessOptions FromConfiguration(IConfiguration configuration, bool? hosted = null) =>
        new(hosted ?? HostedAuth.IsHostedBuild, (configuration[OwnerSetting] ?? "").Trim());

    /// <summary>The owner's id as a number, or null when it is unset or is not a positive whole number.</summary>
    public long? OwnerId =>
        long.TryParse(OwnerUserId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : null;
}

/// <summary>Whether one caller may use the Amazon seller account, and what to tell them if not.</summary>
/// <param name="Code">
/// Why, for a log or a test: <c>desktop</c>, <c>owner</c>, <c>own_grant</c>, <c>not_owner</c>,
/// <c>not_connected</c>, <c>not_signed_in</c> or <c>owner_not_configured</c>. The <see cref="State"/>
/// a caller branches on is the same for every refusal.
/// </param>
public sealed record AmazonAccessDecision(bool Allowed, string State, string Code, string Headline, string NextAction);

public static class AmazonAccess
{
    /// <summary>The state every refusal carries. One word for a client to branch on.</summary>
    public const string RefusedState = "not_your_amazon_account";

    public const string AllowedState = "ok";

    /// <summary>
    /// The whole rule. Pure, so every case of it is provable without a server.
    /// </summary>
    /// <remarks>
    /// Closed by default on hosted: an unset owner, an owner id that is not a number, and a request
    /// with nobody signed in all refuse. The only way to be allowed there is to be signed in as
    /// exactly the configured id.
    /// </remarks>
    /// <param name="hasOwnGrant">
    /// True when this user connected their own Amazon seller account and the request will run on it.
    /// The gate is then "the grant you are using is your own", and being the owner has nothing to do
    /// with it. See <see cref="AmazonSellerAccounts"/>.
    /// </param>
    /// <param name="canConnect">True when this deployment lets sellers connect their own accounts.</param>
    public static AmazonAccessDecision Decide(
        AmazonAccessOptions options, long? currentUserId, bool hasOwnGrant = false, bool canConnect = false)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Hosted)
            return new(true, AllowedState, "desktop", "", "");

        if (currentUserId is not null && hasOwnGrant)
            return new(true, AllowedState, "own_grant", "", "");

        // Somebody signed in with no grant of their own, on a deployment where they can get one, and
        // who is not the owner: told to connect, rather than told the account is somebody else's.
        if (canConnect && currentUserId is { } signedIn && signedIn != options.OwnerId)
            return new(false, RefusedState, NotConnectedCode,
                "Connect your Amazon seller account first. Nothing was sent to Amazon.",
                "Open Settings in Snapraisal and tap Connect Amazon.");

        if (options.OwnerId is not { } owner)
            return Refuse("owner_not_configured",
                "Whoever runs this site has to set Credentials__AmazonOwnerUserId before anybody can list on Amazon from it.");

        if (currentUserId is not { } user)
            return Refuse("not_signed_in", "Sign in, then try again.");

        return user == owner
            ? new(true, AllowedState, "owner", "", "")
            : Refuse("not_owner",
                "Nothing to do. You can still see Amazon prices, and eBay listing works on your own eBay account.");
    }

    /// <summary>The refusal code for "you could connect your own Amazon account and have not".</summary>
    public const string NotConnectedCode = "not_connected";

    /// <summary>What <c>/api/amazon/access</c> calls that same situation.</summary>
    public const string ConnectState = "connect_amazon";

    private static AmazonAccessDecision Refuse(string code, string nextAction) =>
        new(false, RefusedState, code,
            "Listing on Amazon is not available on this account. Nothing was sent to Amazon.",
            nextAction);

    /// <summary>The decision for the request in flight.</summary>
    public static AmazonAccessDecision Decide(HttpContext context)
    {
        var user     = HostedAuth.CurrentUserId(context);
        var accounts = context.RequestServices.GetService<AmazonSellerAccounts>();

        return Decide(Options(context.RequestServices), user,
            hasOwnGrant: accounts?.OwnGrant(user) is not null,
            canConnect:  accounts?.Enabled == true);
    }

    /// <summary>
    /// Records or withdraws the production agreement for whoever is asking: on their own grant when
    /// they have one, otherwise on the deployment's (which only the owner may do).
    /// </summary>
    public static void RecordConsent(HttpContext context, bool agree)
    {
        var user     = HostedAuth.CurrentUserId(context);
        var accounts = context.RequestServices.GetService<AmazonSellerAccounts>();

        if (user is { } id && accounts?.OwnGrant(id) is not null)
        {
            accounts.RecordConsent(id, agree);
            return;
        }

        context.RequestServices.GetRequiredService<IAmazonConsent>().Record(agree, user);
    }

    /// <summary>
    /// The registered options, or — where nothing registered any — the build's own answer with no
    /// owner. On the hosted build that refuses everybody, which is the safe way to have forgotten.
    /// </summary>
    public static AmazonAccessOptions Options(IServiceProvider services) =>
        services.GetService<AmazonAccessOptions>() ?? new AmazonAccessOptions(HostedAuth.IsHostedBuild, "");

    /// <summary>
    /// A refusal as JSON. HTTP 200 with a state, like every other Amazon answer in this app.
    /// </summary>
    /// <remarks>
    /// Carries both <c>state</c> (what the submit routes answer with) and <c>status</c> (what the
    /// fill routes answer with), so a client written against either reads the same word.
    /// </remarks>
    public static object Describe(AmazonAccessDecision decision) => new
    {
        state          = decision.State,
        status         = decision.State,
        code           = decision.Code,
        headline       = decision.Headline,
        message        = decision.Headline,
        nextAction     = decision.NextAction,
        awaitingAmazon = false,
        canSubmit      = false,
    };

    public enum Reply { Json, Text, Html }

    /// <summary>
    /// Carried by every endpoint <see cref="AmazonOwnerOnly"/> closed, so the routes can be walked and
    /// each one checked for having the gate. See AmazonRouteAuditTests.
    /// </summary>
    public sealed class OwnerGate
    {
        public static readonly OwnerGate Instance = new();
        private OwnerGate() { }
    }

    /// <summary>
    /// Closes a route to everybody but the owner on the hosted build. Does nothing on the desktop one.
    /// </summary>
    public static RouteHandlerBuilder AmazonOwnerOnly(this RouteHandlerBuilder builder, Reply reply = Reply.Json) =>
        builder.WithMetadata(OwnerGate.Instance).AddEndpointFilter(async (context, next) =>
        {
            var decision = Decide(context.HttpContext);
            if (decision.Allowed) return await next(context);

            return reply switch
            {
                Reply.Text => Results.Text($"{decision.Headline}\n{decision.NextAction}\n", "text/plain"),
                Reply.Html => Results.Content(
                    "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Amazon</title></head>" +
                    "<body style=\"font:16px system-ui;padding:40px;max-width:640px;margin:auto\"><h1>Amazon</h1><p>" +
                    System.Net.WebUtility.HtmlEncode(decision.Headline) + "</p><p>" +
                    System.Net.WebUtility.HtmlEncode(decision.NextAction) + "</p></body></html>",
                    "text/html; charset=utf-8", statusCode: StatusCodes.Status403Forbidden),
                _ => Results.Ok(Describe(decision)),
            };
        });

    // ── /api/setup/save ───────────────────────────────────────────────────────────────────────

    /// <summary>True when a settings save names any Amazon field at all.</summary>
    public static bool TouchesAmazon(CredentialsPatch patch) =>
        patch.AmazonClientId is not null || patch.AmazonClientSecret is not null ||
        patch.AmazonRefreshToken is not null || patch.AmazonMarketplaceId is not null ||
        patch.AmazonSellerId is not null || patch.AmazonSandbox is not null ||
        patch.AmazonProductionConsent is not null;

    /// <summary>
    /// What the general settings save does with the Amazon fields on the hosted build.
    /// </summary>
    /// <returns>A refusal to answer with, or null to carry on saving the rest.</returns>
    /// <remarks>
    /// <para>
    /// The Amazon page posts to <c>/api/setup/save</c>, the same route every other setting uses, and
    /// that route writes into the CALLER'S OWN row. On hosted that is the wrong place twice over: the
    /// connection comes from the server's environment, not from anybody's row, and the agreement is a
    /// fact about the deployment's one seller account, not about whoever is signed in.
    /// </para>
    /// <para>
    /// So for anybody but the owner a save that names an Amazon field is refused whole. For the owner
    /// the tick box is recorded where the guard reads it (<see cref="IAmazonConsent"/>), and every
    /// Amazon field is then taken off the patch so none of them is written to a user row.
    /// </para>
    /// </remarks>
    public static IResult? OnSetupSave(CredentialsPatch patch, HttpContext context)
    {
        var options = Options(context.RequestServices);
        if (!options.Hosted || !TouchesAmazon(patch)) return null;

        var decision = Decide(context);
        if (!decision.Allowed) return Results.Ok(Describe(decision));

        if (patch.AmazonProductionConsent is { } agree)
            RecordConsent(context, agree);

        patch.AmazonClientId = patch.AmazonClientSecret = patch.AmazonRefreshToken = null;
        patch.AmazonMarketplaceId = patch.AmazonSellerId = null;
        patch.AmazonSandbox = null;
        patch.AmazonProductionConsent = null;
        return null;
    }

    // ── Registration ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers who owns the Amazon account, where the production agreement lives, and the
    /// <see cref="AmazonOptions"/> every Amazon service takes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Desktop:</b> the options are what the seller typed on the Amazon page, with configuration as
    /// the fallback — as before. The agreement is read live from the same credentials file.
    /// </para>
    /// <para>
    /// <b>Hosted:</b> the options are built from configuration ALONE. They used to be built from
    /// "the credentials store", which on hosted is the row of whoever happened to make the first
    /// request that needed them — so a user who had saved Amazon values (or just the consent tick)
    /// into their own row could become the deployment's Amazon configuration by being first after a
    /// restart. No user row is consulted now. The agreement comes from
    /// <see cref="ServerAmazonConsent"/>, and only counts when the owner recorded it.
    /// </para>
    /// </remarks>
    public static void AddAmazon(WebApplicationBuilder builder, bool? hosted = null)
    {
        var access = AmazonAccessOptions.FromConfiguration(builder.Configuration, hosted);
        builder.Services.AddSingleton(access);

        if (access.Hosted)
        {
            builder.Services.TryAddSingleton<IAmazonConsent>(sp =>
                new ServerAmazonConsent(sp.GetRequiredService<ListingDatabase>().DatabasePath, access));

            // Whose grant a request runs on. The server's connection is built from configuration
            // alone, as before; a seller who connected their own account gets theirs instead, and
            // only theirs. AmazonOptions is resolved per request for that reason, never held.
            var connect = AmazonSellerConnectOptions.FromConfiguration(builder.Configuration);
            builder.Services.AddSingleton(connect);
            builder.Services.AddHttpContextAccessor();
            AmazonSellerConnectEndpoints.AddServices(builder.Services, builder.Configuration);

            builder.Services.AddSingleton(sp =>
            {
                var consent = sp.GetRequiredService<IAmazonConsent>();
                var server  = AmazonOptions.FromConfiguration(builder.Configuration).WithLiveConsent(() => consent.At);

                return new AmazonSellerAccounts(server, access, connect,
                    () => new AmazonSellerGrantStore(sp.GetRequiredService<ListingDatabase>(),
                                                     CredentialCipher.FromConfiguration(builder.Configuration)),
                    sp.GetRequiredService<IHttpContextAccessor>());
            });
            builder.Services.AddTransient(sp => sp.GetRequiredService<AmazonSellerAccounts>().Current);
            return;
        }

        builder.Services.TryAddSingleton<IAmazonConsent>(sp => new StoredAmazonConsent(
            sp.GetRequiredService<CredentialsStore>(),
            AmazonOptions.FromConfiguration(builder.Configuration).ProductionConsentAt));

        builder.Services.AddSingleton(sp =>
        {
            var consent = sp.GetRequiredService<IAmazonConsent>();
            return AmazonOptions
                .FromCredentials(sp.GetRequiredService<CredentialsStore>().Get(), builder.Configuration)
                .WithLiveConsent(() => consent.At);
        });
    }
}

// ── Where the production agreement lives ──────────────────────────────────────────────────────

/// <summary>
/// The seller's agreement that a submission may create a real listing on their Amazon account.
/// </summary>
public interface IAmazonConsent
{
    /// <summary>When it was agreed to, or empty. Read at the moment of asking, never cached.</summary>
    string At { get; }

    /// <summary>Records the agreement now, or withdraws it.</summary>
    /// <param name="userId">Who is saying so. Null on the desktop build, where there is one person.</param>
    void Record(bool agree, long? userId);
}

/// <summary>
/// The desktop build's agreement: the same <c>AmazonProductionConsentAt</c> in credentials.json that
/// the tick box on the Amazon page writes, with configuration as the fallback it always was.
/// </summary>
public sealed class StoredAmazonConsent(CredentialsStore store, string configured) : IAmazonConsent
{
    public string At
    {
        get
        {
            var stored = store.Get().AmazonProductionConsentAt;
            return string.IsNullOrWhiteSpace(stored) ? configured ?? "" : stored.Trim();
        }
    }

    public void Record(bool agree, long? userId) =>
        store.Save(new CredentialsPatch { AmazonProductionConsent = agree });
}

/// <summary>
/// The hosted build's agreement: one row in the deployment's own database, beside the users table.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not in a user's credential row</b>, which is where <see cref="CredentialsStore"/> would put
/// it. A row belongs to whoever is signed in, so an agreement stored there could be written by any
/// user into their own row — and the old startup code would then have read it as the deployment's.
/// This table has no route that writes it except <c>POST /api/amazon/consent</c> (and the Amazon
/// page's save), both of which are closed to everybody but the owner.
/// </para>
/// <para>
/// <b>Bound to the owner.</b> The row records who agreed, and <see cref="At"/> answers only while
/// that is still the configured owner. Pointing <c>Credentials__AmazonOwnerUserId</c> at a different
/// account does not hand them the previous owner's agreement.
/// </para>
/// <para>
/// It is in <c>App_Data/ing_listing_engine.db</c>, which on the server is on the <c>/data</c> volume
/// and in the nightly backup, so it survives a container being replaced. A database that cannot be
/// read answers "no agreement": the failure refuses a real listing rather than allowing one.
/// </para>
/// </remarks>
public sealed class ServerAmazonConsent : IAmazonConsent
{
    private readonly string _databasePath;
    private readonly AmazonAccessOptions _access;
    private readonly object _gate = new();

    public ServerAmazonConsent(string databasePath, AmazonAccessOptions access)
    {
        _databasePath = databasePath;
        _access = access;

        using var connection = Open();
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS amazon_production_consent (
                id         INTEGER PRIMARY KEY CHECK (id = 1),
                consent_at TEXT    NOT NULL,
                user_id    INTEGER NOT NULL
            );
            """;
        create.ExecuteNonQuery();
    }

    public string At
    {
        get
        {
            if (_access.OwnerId is not { } owner) return "";

            try
            {
                lock (_gate)
                {
                    using var connection = Open();
                    using var read = connection.CreateCommand();
                    read.CommandText = "SELECT consent_at FROM amazon_production_consent WHERE id = 1 AND user_id = @owner;";
                    read.Parameters.AddWithValue("@owner", owner);
                    return read.ExecuteScalar() as string ?? "";
                }
            }
            catch (SqliteException)
            {
                return "";
            }
        }
    }

    /// <remarks>
    /// Refuses anybody but the configured owner here as well as at the route. The route is the gate;
    /// this is so that a future caller which forgets the gate still cannot record an agreement on
    /// somebody else's seller account.
    /// </remarks>
    public void Record(bool agree, long? userId)
    {
        if (_access.OwnerId is not { } owner || userId != owner)
            throw new InvalidOperationException("Only the owner of the Amazon account can record or withdraw this agreement.");

        lock (_gate)
        {
            using var connection = Open();
            using var write = connection.CreateCommand();
            if (agree)
            {
                write.CommandText = """
                    INSERT INTO amazon_production_consent (id, consent_at, user_id) VALUES (1, @at, @user)
                    ON CONFLICT(id) DO UPDATE SET consent_at = excluded.consent_at, user_id = excluded.user_id;
                    """;
                write.Parameters.AddWithValue("@at", DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture));
                write.Parameters.AddWithValue("@user", owner);
            }
            else
            {
                write.CommandText = "DELETE FROM amazon_production_consent;";
            }
            write.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString());
        connection.Open();
        return connection;
    }
}

// ── The two routes the phone app asks ─────────────────────────────────────────────────────────

/// <summary>
/// <c>GET /api/amazon/access</c> — may this user list on Amazon — and <c>POST /api/amazon/consent</c>,
/// where the owner agrees that submissions may create real listings.
/// </summary>
public static class AmazonAccessEndpoints
{
    public const string AccessPath  = "/api/amazon/access";
    public const string ConsentPath = "/api/amazon/consent";

    /// <summary>The body of <see cref="ConsentPath"/>. Nullable so that "not said" is not read as "no".</summary>
    public sealed record ConsentRequest(bool? Agree);

    public static void Map(WebApplication app)
    {
        app.MapGet(AccessPath, (HttpContext context, AmazonOptions options) =>
            Results.Ok(Describe(AmazonAccess.Decide(context), options)));

        app.MapPost(ConsentPath, (ConsentRequest request, HttpContext context, AmazonOptions options,
                                  IAmazonConsent consent, ActionLog log) =>
        {
            // Asked for rather than assumed, like every other fact on this path. A body with no
            // "agree" in it is somebody's bug, and recording an agreement — or a withdrawal — on the
            // strength of a missing field is this app deciding on the seller's behalf.
            if (request.Agree is not { } agree)
                return Results.Ok(new
                {
                    state      = "bad_request",
                    headline   = "Nothing was changed: the request did not say whether you agree.",
                    nextAction = "Send { \"agree\": true } to agree, or { \"agree\": false } to withdraw.",
                    access     = Describe(AmazonAccess.Decide(context), options),
                });

            AmazonAccess.RecordConsent(context, agree);
            options = context.RequestServices.GetRequiredService<AmazonOptions>();

            // The fact and the environment. Never a credential, and not who — the log is per account.
            log.Add("Info", agree ? "Amazon production agreement recorded" : "Amazon production agreement withdrawn",
                $"Environment: {options.Environment}");

            return Results.Ok(new
            {
                state      = agree ? "agreed" : "withdrawn",
                headline   = agree
                    ? "Recorded. Submissions from this account may now create real listings on your Amazon seller account."
                    : "Withdrawn. Nothing will be sent to your real Amazon seller account until you agree again.",
                nextAction = "",
                access     = Describe(AmazonAccess.Decide(context), options),
            });
        }).AmazonOwnerOnly();
    }

    /// <summary>
    /// The answer to "should this user be shown List on Amazon".
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>canList</c> is true exactly when a submission from this user would not be refused before it
    /// reached Amazon: they own the account, the five values are present, and either this is the
    /// sandbox or production has been agreed to. It does not prove Amazon will issue a token — that
    /// costs a network call and is what <c>/api/amazon/status</c> is for.
    /// </para>
    /// <para>
    /// Anybody who is not the owner is told the account is not theirs and nothing else about it:
    /// not whether it is configured, and not whether or when the owner agreed.
    /// </para>
    /// </remarks>
    public static object Describe(AmazonAccessDecision decision, AmazonOptions options)
    {
        var environment = options.Environment.ToString();

        if (!decision.Allowed)
        {
            var canConnect = decision.Code == AmazonAccess.NotConnectedCode;
            return new
            {
                canList      = false,
                state        = canConnect ? AmazonAccess.ConnectState : decision.State,
                reason       = canConnect
                    ? "Connect your own Amazon seller account to list on Amazon from Snapraisal."
                    : decision.Headline,
                environment,
                configured   = false,
                consentAt    = (string?)null,
                needsConsent = false,
                grant        = "none",
                canConnect,
            };
        }

        var configured   = options.CanCall;
        var consentAt    = options.ProductionConsentAt.Trim();
        var needsConsent = !options.Sandbox && consentAt.Length == 0;

        var (state, reason) =
            !configured  ? ("not_configured", options.CallProblem?.Reason ?? "Amazon is not connected.") :
            needsConsent ? ("needs_consent",
                            "Amazon is connected to a real seller account. Before anything is sent, agree that " +
                            "submissions may create real listings on it.") :
            options.Sandbox ? (AmazonAccess.AllowedState,
                            "Amazon is connected to the sandbox. Submissions are rehearsals and create nothing real.") :
                           (AmazonAccess.AllowedState,
                            "Amazon is connected, and you agreed that submissions may create real listings.");

        return new
        {
            canList      = configured && !needsConsent,
            state,
            reason,
            environment,
            configured,
            consentAt    = consentAt.Length == 0 ? null : consentAt,
            needsConsent,
            grant        = options.Grant == AmazonGrantKind.Seller ? "own" : "server",
            canConnect   = false,
        };
    }
}
