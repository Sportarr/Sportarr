using FluentValidation;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Polly;
using Polly.Extensions.Http;
using Sportarr.Api.Data;
using Sportarr.Api.Health;
using Sportarr.Api.Middleware;
using Sportarr.Api.Services;
using Sportarr.Api.Services.MotorsportLive;
using Sportarr.Api.Services.Interfaces;
using Sportarr.Api.Services.Ldap;
using Sportarr.Api.Services.SingleSignOn;
using Sportarr.Api.Validators;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Sportarr.Api.Startup;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// CORS policy name for public, unauthenticated endpoints that browser-based
    /// plugin config pages probe cross-origin (e.g. /api/health). Apply with
    /// .RequireCors(ServiceCollectionExtensions.PublicProbeCorsPolicy).
    /// </summary>
    public const string PublicProbeCorsPolicy = "PublicProbe";

    internal static string LoginRateLimitPartitionKey(Microsoft.AspNetCore.Http.HttpContext context)
    {
        return ConnectionPeer.GetRateLimitAddress(context)?.ToString() ?? "unknown";
    }

    private static bool IsPreparedSsoTest(Microsoft.AspNetCore.Http.HttpContext context)
    {
        if (!context.Request.Path.Equals(SsoProviderSettings.StartPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var testId = context.Request.Query["test"].ToString();
        return testId.Length > 0 &&
               context.RequestServices.GetService<SsoPendingStore>()?.PeekPreparedTest(testId) != null;
    }

    public static IServiceCollection AddSportarrHttpClients(this IServiceCollection services)
    {
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, CertificateValidationFilter>();
        // Default named HttpClient used by services that don't configure their own.
        // PooledConnectionLifetime keeps DNS fresh (Docker container names rotate),
        // timeout prevents hung calls from pinning thread pool threads.
        services.AddHttpClient(string.Empty)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            });

        // EPG/XMLTV downloads can be very large gzipped feeds, so allow a longer timeout.
        services.AddHttpClient("EpgClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(5);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            });

        // PooledConnectionLifetime ensures DNS is re-resolved periodically (important for Docker container name resolution)
        services.AddHttpClient("DownloadClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(100);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            });

        // Self-signed certificate bypass for qBittorrent/other clients behind reverse proxies
        services.AddHttpClient("DownloadClientSkipSsl")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
                }
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(100);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            });

        // League/event poster and fanart downloads for the local Kodi NFO writer.
        services.AddHttpClient("MetadataImageClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The image URLs come from remote metadata. Each connection,
                // redirect hops too, must go to a public address.
                ConnectCallback = ConnectMetadataImageAsync
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            });

        // GitHub API lookups (update checks, plugin release downloads).
        services.AddHttpClient("GitHub")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler())
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"Sportarr/{Sportarr.Api.Version.GetFullVersion()}");
            });

        // Live status from motorsport timing sources (the series' own, or ESPN). A
        // server can send gzip without a request for it, so every encoding
        // is accepted and decoded. The timeout is short because the DVR
        // scheduler waits for the answer.
        services.AddHttpClient(MotorsportTimingFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                ConnectTimeout = TimeSpan.FromSeconds(4),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                ConnectCallback = MotorsportTimingConnect.Ipv4FirstAsync
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                // The largest page, the MotoGP season calendar, is about 1 MB.
                client.MaxResponseContentBufferSize = 5 * 1024 * 1024;
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    $"Sportarr/{Sportarr.Api.Version.GetFullVersion()} (+https://github.com/Sportarr/Sportarr)");
            });

        // Torrent-file resolution: redirects are validated by hand (to
        // catch cross-scheme magnet: redirects), so auto-redirect is OFF.
        services.AddHttpClient("TorrentResolver")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
            })
            .ConfigureHttpClient(ConfigureTorrentResolverClient);

        services.AddHttpClient("TorrentResolverSkipSsl")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
                }
            })
            .ConfigureHttpClient(ConfigureTorrentResolverClient);

        // Downloads a release package for the built-in update. A package is
        // large, so the timeout is long.
        // With the loopback test source in use, the handler follows no redirect.
        services.AddHttpClient(InstallUpdateService.DownloadHttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => LatestReleaseClient.CreateHandler(LatestReleaseClient.OverrideInUse))
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd(InstallUpdateService.DownloadUserAgent);
            });

        // The update check uses this client too. With the loopback test
        // source in use, its handler follows no redirect.
        services.AddHttpClient("TrashGuides")
            .ConfigurePrimaryHttpMessageHandler(() => LatestReleaseClient.CreateHandler(LatestReleaseClient.OverrideInUse))
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0 (https://github.com/Sportarr/Sportarr)");
                client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            });

        // Indexer searches with rate limiting and Polly retry policy
        // The retry policy is registered before the rate limiter so that it
        // sits outside it. Registered the other way round, the limiter only
        // saw the first attempt and every retry went straight out, so a
        // transient failure produced a burst of four requests at whatever
        // speed the network allowed, right past the request delay the user
        // configured for that indexer.
        services.AddTransient<IndexerQueryQuotaHandler>();
        RegisterIndexerClient("IndexerClient", false);
        RegisterIndexerClient("IndexerClientSkipSsl", true);

        void RegisterIndexerClient(string name, bool skipSsl)
        {
            var builder = services.AddHttpClient(name)
                .AddTransientHttpErrorPolicy(policyBuilder =>
                    policyBuilder.WaitAndRetryAsync(
                        retryCount: 3,
                        sleepDurationProvider: retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                        onRetry: (outcome, timespan, retryCount, context) =>
                        {
                            Console.WriteLine($"[Indexer] Retry {retryCount} after {timespan.TotalSeconds}s due to {outcome.Exception?.Message ?? outcome.Result.StatusCode.ToString()}");
                        }))
                .AddHttpMessageHandler<IndexerQueryQuotaHandler>()
                .ConfigureHttpClient((sp, client) =>
                {
                    var timeoutSeconds = 30;
                    try
                    {
                        var configService = sp.GetRequiredService<ConfigService>();
                        var config = configService.GetConfigAsync().GetAwaiter().GetResult();
                        timeoutSeconds = Math.Max(5, config.IndexerHttpTimeoutSeconds);
                    }
                    catch
                    {
                        // Config can be unavailable during early startup.
                    }
                    client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
                });

            if (skipSsl)
            {
                builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
                    }
                });
            }
            else
            {
                builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
                });
            }
        }

        // BTN requires a dedicated client: no auto-redirect (so Cloudflare/site redirects surface as
        // 3xx rather than silently resolving to an HTML page), and a recognised User-Agent.
        services.AddHttpClient("BtnClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                // BTN's API only accepts user agents it recognizes as
                // established client apps; unknown UAs are rejected (verified
                // live). Present an allowlisted one until Sportarr is
                // registered with the tracker.
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sonarr/4.0.14.3025");
            });

        // IPTV stream proxying (avoids CORS issues in browser)
        services.AddHttpClient("StreamProxy")
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                // Redirects are followed by the proxy endpoint so it can
                // distinguish a usable final response from an unresolved or
                // looping redirect instead of returning a bare 3xx to HLS.js.
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(1),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                // SSRF guard: the stream proxy is reachable anonymously and fetches
                // caller-supplied URLs, so validate the actual IP on every connection
                // (initial request + each redirect hop) and refuse internal targets.
                // The admin's trusted networks (LAN tuners like an HDHomeRun) are
                // read per connection, so a settings change applies without a
                // restart.
                ConnectCallback = async (ctx, ct) =>
                {
                    var config = await sp.GetRequiredService<Sportarr.Api.Services.ConfigService>().GetConfigAsync();
                    var trusted = Sportarr.Api.Helpers.SsrfGuard.ParseTrustedNetworks(config.IptvTrustedNetworks);
                    return await Sportarr.Api.Helpers.SsrfGuard.ConnectValidatedAsync(ctx.DnsEndPoint, trusted, ct);
                }
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(5);
            });

        // IPTV services (source syncing, channel testing, API calls)
        // CRITICAL: Allow redirects - many IPTV providers (especially Xtream Codes) use 302 redirects
        services.AddHttpClient("IptvClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.18 LibVLC/3.0.18");
            });

        // Sportarr API client (sportarr.net) for sports metadata.
        // Timeout of 90s rather than the previous 30s. Cache hits on
        // sportarr.net come back in <100ms regardless; the long tail
        // is cache misses, where sportarr.net has to go upstream to
        // TheSportsDB. On slow-upstream days TheSportsDB can take
        // 30-90s to respond, and the prior 30s cap was firing before
        // those responses landed -- every cold-cache historical
        // season for the user's library was timing out and being
        // skipped, leaving gaps in the local Sportarr DB even when
        // a few extra seconds would have completed the fetch. The
        // outer 90s also leaves enough room for the Polly retry
        // policy below (2s+4s+8s+16s = 30s of backoff alone) to
        // actually fire its full sequence on transient 5xx, instead
        // of being clipped by the request timeout half-way through.
        // Outermost handler that tallies one hub HTTP call per logical
        // request into the ambient SyncMetrics counter (registered before
        // the Polly policy below so retries aren't double-counted).
        services.AddTransient<SyncHttpCountingHandler>();
        // The gate is shared, because pacing only works if every hub call
        // waits on the same one. The handler around it must NOT be, because
        // IHttpClientFactory rebuilds its pipeline on a timer and a
        // DelegatingHandler accepts an InnerHandler only once.
        services.AddSingleton<HubPacingGate>();
        services.AddTransient<HubRequestPacer>();

        services.AddHttpClient<SportarrApiClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1)
            })
            .ConfigureHttpClient(client =>
            {
                // The ceiling for the whole attempt chain, not one request.
                // At ninety seconds a slow endpoint burned the entire budget
                // on the first two tries and the retries that would have
                // succeeded never ran. Each individual attempt is capped at
                // ninety seconds by the timeout policy below.
                client.Timeout = TimeSpan.FromMinutes(8);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
            })
            .AddHttpMessageHandler<SyncHttpCountingHandler>()
            // Retry transient 5xx / network errors with a short exponential
            // backoff (2s, 4s, 8s). Retry 429 separately with a much longer
            // base (8s, 16s, 32s, 64s) and honor the server's Retry-After
            // header when present. 429 means sportarr.net is explicitly
            // asking us to slow down, so doubling down with a fast retry
            // schedule would make things worse for everyone.
            .AddPolicyHandler(HttpPolicyExtensions
                .HandleTransientHttpError()
                .OrResult(r => r.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                // An attempt cut short by the per-attempt timeout below is a
                // transient failure like any other and has to be retried,
                // otherwise adding that timeout would just fail faster.
                .Or<Polly.Timeout.TimeoutRejectedException>()
                .WaitAndRetryAsync(
                    retryCount: 4,
                    sleepDurationProvider: (attempt, outcome, _) =>
                    {
                        var status = outcome.Result?.StatusCode;
                        if (status == System.Net.HttpStatusCode.TooManyRequests)
                        {
                            var retryAfter = outcome.Result?.Headers.RetryAfter?.Delta;
                            if (retryAfter is { } hint && hint > TimeSpan.Zero)
                            {
                                return hint;
                            }
                            return TimeSpan.FromSeconds(Math.Pow(2, attempt + 2));
                        }
                        return TimeSpan.FromSeconds(Math.Pow(2, attempt));
                    },
                    onRetryAsync: (outcome, timespan, retryAttempt, _) =>
                    {
                        var status = outcome.Result?.StatusCode.ToString() ?? outcome.Exception?.GetType().Name ?? "unknown";
                        Console.WriteLine($"[SportarrAPI] Retry {retryAttempt} after {timespan.TotalSeconds:F1}s ({status})");
                        return Task.CompletedTask;
                    }))
            // Order matters here, because each handler added is nested
            // inside the one before it.
            //
            // The pacer sits below the retry policy, so a retried attempt
            // waits its turn like any other call. Above it, retries would
            // jump the queue and keep the flood going.
            //
            // It sits ABOVE the per-attempt timeout, so waiting for a slot is
            // not counted as time spent on the request. Nested the other way,
            // a Retry-After longer than the ceiling, or a deep enough queue,
            // timed the call out before it was ever sent, and the retry
            // policy then treated that as a failure worth repeating.
            .AddHttpMessageHandler<HubRequestPacer>()
            // Per-attempt ceiling, inside the retry above. Without it the
            // client's own timeout covered every attempt together, so one
            // slow response ate the budget the later attempts needed.
            .AddPolicyHandler(Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromSeconds(90)));

        return services;
    }

    /// <summary>
    /// The limit on sign-in attempts. The password login and the two public
    /// single sign-on routes share it.
    /// </summary>
    public static IServiceCollection AddSportarrLoginRateLimit(this IServiceCollection services)
    {
        // Throttle login attempts per client IP to blunt online password guessing.
        // The login endpoint opts in via .RequireRateLimiting("login").
        // The key is the forwarded client only when the TCP peer is private.
        // A public caller sets X-Forwarded-For itself and could get a new budget.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.OnRejected = (rejected, _) =>
            {
                // A browser arrives at the two single sign-on routes by a
                // page load. An empty 429 page tells the person nothing, so
                // the browser goes to the login page, which has the text.
                var request = rejected.HttpContext.Request;
                if (request.Path.Equals(SsoProviderSettings.StartPath, StringComparison.OrdinalIgnoreCase) ||
                    request.Path.Equals(SsoProviderSettings.CallbackPath, StringComparison.OrdinalIgnoreCase))
                {
                    rejected.HttpContext.Response.Redirect($"{request.PathBase}/login?error={SsoException.Busy}");
                }

                return ValueTask.CompletedTask;
            };
            options.AddPolicy("login", httpContext =>
            {
                // A test sign-in from the settings page does not use the
                // budget up. Only a signed-in page can prepare one, and the
                // id is a long random value. An id that is not known counts.
                if (IsPreparedSsoTest(httpContext))
                {
                    return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("sso-test");
                }

                return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: LoginRateLimitPartitionKey(httpContext),
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0
                    });
            });
        });

        return services;
    }

    /// <summary>
    /// The HTTP clients for the single sign-on provider and the services of
    /// the sign-in. The tests call this too, so they run with these limits.
    /// </summary>
    public static IServiceCollection AddSportarrSingleSignOn(this IServiceCollection services)
    {
        // One client for each Certificate Validation mode. A test sign-in
        // can then run with a mode that is not saved yet.
        foreach (var mode in SsoProviderClient.CertificateModes)
        {
            services.AddHttpClient(SsoProviderClient.ClientName(mode))
                .ConfigurePrimaryHttpMessageHandler(() =>
                {
                    // No redirects. An answer must come from the address that was asked.
                    var handler = new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                        ConnectTimeout = SsoProviderClient.RequestTimeout
                    };
                    CertificateValidationPolicy.ForMode(mode).Configure(handler);
                    return handler;
                })
                .ConfigureHttpClient(client =>
                {
                    client.Timeout = SsoProviderClient.RequestTimeout;
                    client.MaxResponseContentBufferSize = SsoProviderClient.MaxAnswerBytes;
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportarr/1.0");
                });
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SsoPendingStore>();
        services.AddSingleton<SsoRunningAddress>();
        services.AddSingleton<SsoDiscoveryCache>();
        services.AddSingleton<SsoProviderClient>();
        services.AddScoped<SingleSignOnService>();

        return services;
    }

    /// <summary>
    /// The LDAP sign-in. The directory is the one seam that talks to a
    /// directory server, so the tests can replace it. The sign-in service
    /// is scoped like the other sign-in services.
    /// </summary>
    public static IServiceCollection AddSportarrLdap(this IServiceCollection services)
    {
        services.AddSingleton<ILdapDirectory, NovellLdapDirectory>();
        services.AddSingleton<LdapTestStore>();
        services.AddScoped<LdapSignInService>();

        return services;
    }

    public static IServiceCollection AddSportarrCoreServices(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<IRateLimitService, RateLimitService>();
        services.AddTransient<RateLimitHandler>();

        services.AddSportarrLoginRateLimit();

        services.AddControllers();
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        });

        services.AddSingleton<ConfigService>();
        services.AddScoped<UserService>();
        services.AddScoped<AuthenticationService>();
        services.AddScoped<SimpleAuthService>();
        services.AddScoped<SessionService>();
        services.AddSportarrSingleSignOn();
        services.AddSportarrLdap();

        services.AddSingleton<DiskSpaceService>();
        services.AddScoped<HealthCheckService>();
        services.AddScoped<BackupService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<INotificationService>(provider =>
            provider.GetRequiredService<NotificationService>());
        // Singleton: holds the live SSE subscriber channels.
        services.AddSingleton<EventStreamService>();
        // Backup-restore reconciliation stack. PathRemap + LibraryRescan
        // are scoped so they pick up a fresh DbContext per request (the
        // db file gets replaced during restore so reusing a singleton
        // would hold the old handle); RestoreReconciliationService
        // composes them.
        services.AddScoped<PathRemapService>();
        services.AddScoped<LibraryRescanService>();
        services.AddScoped<RestoreReconciliationService>();
        services.AddScoped<IRemotePathMappingService, RemotePathMappingService>();

        return services;
    }

    public static IServiceCollection AddSportarrIndexing(this IServiceCollection services)
    {
        services.AddSingleton<DownloadOwnershipCoordinator>();
        services.AddScoped<DownloadClientService>();
        services.AddScoped<QueueRemovalService>();
        services.AddScoped<IndexerStatusService>();
        services.AddScoped<IndexerSearchService>();
        services.AddScoped<ReleaseMatchingService>();
        services.AddSingleton<ReleaseMatchScorer>();
        services.AddScoped<ReleaseVerdictService>();
        services.AddScoped<ReleaseCacheService>();
        services.AddSingleton<SearchQueueService>();
        services.AddSingleton<SearchResultCache>();
        services.AddSingleton<CustomFormatMatchCache>();
        services.AddSingleton<SearchHistoryService>();
        services.AddScoped<AutomaticSearchService>();
        services.AddScoped<DelayProfileService>();
        services.AddScoped<QualityDetectionService>();
        services.AddScoped<ReleaseEvaluator>();
        services.AddScoped<ReleaseProfileService>();
        services.AddScoped<CustomFormatService>();
        services.AddScoped<TrashGuideSyncService>();
        services.AddScoped<SeasonSearchService>();

        return services;
    }

    public static IServiceCollection AddSportarrFileServices(this IServiceCollection services)
    {
        // The background send of an accepted pending import keeps these after the request scope ends. They must hold no scoped state.
        services.AddScoped<MediaFileParser>();
        services.AddScoped<MediaFileInspector>();
        // Singleton: the watcher and the importer run in different scopes and
        // must share the same suppression list.
        services.AddSingleton<ImportFileSuppressionService>();
        services.AddScoped<SportsFileNameParser>();
        services.AddScoped<FileNamingService>();
        services.AddScoped<EpisodeNumberResolver>();
        services.AddScoped<FileRenameService>();
        services.AddScoped<EventPartDetector>();
        services.AddScoped<FileFormatManager>();
        // Singleton: the decode checks run in the background, outside any
        // import scope, and every scope must share one cache of outcomes.
        services.AddSingleton<VideoIntegrityVerifier>();
        services.AddScoped<FileImportService>();
        services.AddScoped<ReleaseChoiceReporter>();
        services.AddScoped<ImportMatchingService>();
        services.AddScoped<LibraryImportService>();
        services.AddScoped<ImportListService>();
        services.AddScoped<LeagueAddService>();
        services.AddScoped<ProvideImportItemService>();
        services.AddScoped<EventQueryService>();
        services.AddScoped<LeagueEventSyncService>();
        services.AddScoped<TeamLeagueDiscoveryService>();
        services.AddScoped<PackImportService>();
        services.AddScoped<LeagueMoveService>();
        services.AddScoped<IMetadataWriterService, MetadataWriterService>();

        return services;
    }

    public static IServiceCollection AddSportarrIptv(this IServiceCollection services)
    {
        services.AddScoped<M3uParserService>();
        services.AddScoped<XtreamCodesClient>();
        services.AddScoped<IptvSourceService>();
        services.AddScoped<ChannelAutoMappingService>();
        services.AddSingleton<FFmpegRecorderService>();
        services.AddSingleton<IKeyframeSampler, FFmpegKeyframeSampler>();
        services.AddSingleton<StreamLoopMonitor>();
        services.AddSingleton<FFmpegStreamService>();
        // Viewer-stream counting for per-source MaxStreams enforcement on
        // the proxy/HDHomeRun path.
        services.AddSingleton<StreamSessionTracker>();
        // Opaque tokens for the upstream URLs in proxied HLS playlists.
        services.AddSingleton<HlsProxyTokenStore>();
        services.AddScoped<DvrRecordingService>();
        services.AddScoped<DvrAssignmentService>();
        services.AddSingleton<DvrEarlyFinishGuard>();
        services.AddSingleton<MotorsportTimingFetcher>();
        services.AddSingleton<IMotorsportLiveProvider, MotoGpLiveProvider>();
        services.AddSingleton<IMotorsportLiveProvider, WorldSbkLiveProvider>();
        services.AddSingleton<IMotorsportLiveProvider, EspnRacingLiveProvider>();
        services.AddSingleton<IMotorsportLiveProvider, BritishSuperbikeLiveProvider>();
        services.AddSingleton<IMotorsportLiveStatusService, MotorsportLiveStatusService>();
        services.AddScoped<EventDvrService>();
        services.AddScoped<DvrQualityScoreCalculator>();
        services.AddScoped<XmltvParserService>();
        services.AddScoped<EpgService>();
        services.AddScoped<EpgSchedulingService>();
        services.AddScoped<EventChannelResolverService>();
        services.AddScoped<FilteredExportService>();
        // Singleton because it caches the iptv-org/database CSV
        // (~30k rows) in memory across requests.
        services.AddSingleton<IptvOrgSyncService>();

        return services;
    }

    public static IServiceCollection AddSportarrBackgroundServices(this IServiceCollection services)
    {
        services.AddSingleton<TaskService>();
        services.AddSingleton<ITaskService>(sp => sp.GetRequiredService<TaskService>());
        services.AddHostedService<TaskQueueRecoveryService>();
        services.AddHostedService<DvrChoiceRecoveryService>();

        services.AddSingleton<DiskScanService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiskScanService>());
        services.AddSingleton<MediaInfoBackfillService>();
        services.AddHostedService(sp => sp.GetRequiredService<MediaInfoBackfillService>());

        services.AddSingleton<TrashSyncBackgroundService>();
        services.AddHostedService(sp => sp.GetRequiredService<TrashSyncBackgroundService>());
        services.AddSingleton<DownloadMonitorWakeSignal>();
        services.AddHostedService<EnhancedDownloadMonitorService>();

        // RssSyncService doubles as the decision engine for externally pushed
        // releases (POST /api/v3/release/push, used by autobrr and similar
        // IRC announce watchers), so the endpoint must resolve the same
        // instance the host runs.
        services.AddSingleton<RssSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<RssSyncService>());

        services.AddSingleton<BacklogSearchService>();
        services.AddHostedService(sp => sp.GetRequiredService<BacklogSearchService>());
        services.AddHostedService<PendingReleaseReaperService>();
        services.AddSingleton<TvScheduleSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<TvScheduleSyncService>());
        services.AddHostedService<FileWatcherService>();
        // LeagueEventAutoSyncService (24h full league walk) is deliberately
        // NOT registered on this branch: the hub changes poller below is
        // being soak-tested as the sole ongoing event ingest. Initial league
        // add still runs its one-time full historical sync (the feed is
        // delta-only and cannot backfill history), and the manual refresh
        // button remains as the escape hatch. Before this promotes to dev,
        // decide the final shape: re-register the auto-sync at a stretched
        // interval (e.g. weekly) as a self-heal pass, or keep poller-only.
        //
        // Singleton + hosted wrapper (same pattern as DiskScanService) so
        // TaskService can trigger an immediate poll cycle on demand — the
        // refresh button's "current" scope is wired to PollNowAsync.
        services.AddSingleton<HubChangesPollerService>();
        services.AddHostedService(sp => sp.GetRequiredService<HubChangesPollerService>());
        services.AddHostedService<DvrSchedulerService>();

        services.AddSingleton<DvrAutoSchedulerService>();
        services.AddHostedService(sp => sp.GetRequiredService<DvrAutoSchedulerService>());

        // Reconciles DvrRecording.Status against actual ffmpeg state -
        // catches crashes, app restarts, frozen upstream sources.
        services.AddHostedService<DvrWatchdogService>();

        // Moves a scheduled recording to a better channel when later EPG
        // data beats the league mapping that first scheduled it.
        services.AddSingleton<DvrChannelReresolveService>();
        services.AddHostedService(sp => sp.GetRequiredService<DvrChannelReresolveService>());

        // Syncs playlists and the guide shortly before a live recording, then
        // re-resolves its channel.
        services.AddScoped<IPreRecordingRefreshActions, PreRecordingRefreshActions>();
        services.AddHostedService<DvrPreRecordingRefreshService>();

        // Downloads finished events from the provider's catchup/timeshift
        // archive (Method=Catchup rows) - the post-air counterpart to the
        // live scheduler above. Method ported from timeshifter by
        // scottrobertson (github.com/scottrobertson/timeshifter).
        services.AddSingleton<CatchupDownloadService>();
        services.AddHostedService(sp => sp.GetRequiredService<CatchupDownloadService>());
        services.AddHostedService<IptvEpgRefreshService>();

        // Auto-unmonitor + delete files for events past Config.EventRetentionDays.
        // Off by default (Config.EnableEventRetention).
        services.AddSingleton<EventRetentionService>();
        services.AddHostedService(sp => sp.GetRequiredService<EventRetentionService>());

        // Daily maintenance: scheduled backups (BackupInterval), recycle-bin
        // cleanup, DVR recording retention, system-event pruning.
        services.AddSingleton<HousekeepingService>();
        services.AddHostedService(sp => sp.GetRequiredService<HousekeepingService>());

        // Periodic health evaluation + OnHealthIssue/OnHealthRestored
        // notifications; previously checks only ran when the UI asked.
        services.AddSingleton<HealthCheckMonitorService>();
        services.AddHostedService(sp => sp.GetRequiredService<HealthCheckMonitorService>());

        // Updates. The health monitor pass runs the update script or the
        // built-in update when automatic updates are on.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<UpdateCheckService>();
        services.AddSingleton<ReleaseListCache>();
        services.AddSingleton<IUpdateScriptRunner, ProcessUpdateScriptRunner>();
        services.AddSingleton<UpdateScriptService>();
        services.AddSingleton<IUpdateEnvironment, SystemUpdateEnvironment>();
        services.AddSingleton<IUpdaterLauncher, ProcessUpdaterLauncher>();
        services.AddSingleton<IUpdateSafety, UpdateSafety>();
        services.AddSingleton<InstallUpdateService>();
        services.AddSingleton<IUpdateMethodSource>(sp => sp.GetRequiredService<InstallUpdateService>());
        services.AddSingleton<AutomaticUpdateService>();

        // Periodic sync of enabled import lists (previously manual-only).
        services.AddSingleton<ImportListSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<ImportListSyncService>());

        return services;
    }

    public static IServiceCollection AddSportarrDatabase(this IServiceCollection services, IConfiguration configuration, string dbPath)
    {
        // One tracker for the whole process. The interceptor writes to it and
        // the health surfaces read it, so a damaged database is reported from
        // in-memory state that still answers when no query can run.
        var databaseHealth = new Sportarr.Api.Services.DatabaseHealthTracker();
        services.AddSingleton(databaseHealth);

        // Single shared interceptor instance. It only does work inside a
        // SyncMetrics measured block (one AsyncLocal read otherwise), so it
        // is safe to attach to every context including the request path.
        var commandCounter = new Sportarr.Api.Data.CommandCountingInterceptor(databaseHealth);
        var dbSettings = DatabaseSettings.FromConfiguration(configuration);

        void ConfigureProvider(DbContextOptionsBuilder options)
        {
            if (dbSettings.Provider == DatabaseProviderKind.Postgres)
            {
                // Postgres migrations live in the separate Sportarr.Migrations.Postgres
                // project/assembly - not alongside the SQLite ones in Sportarr.Data - so
                // Migrate() only ever sees the Postgres-only migration history. See that
                // project's csproj comment for why it's a separate assembly rather than a
                // subfolder of Sportarr.Data.
                options.UseNpgsql(dbSettings.ResolvePostgresConnectionString(),
                    npgsql => npgsql.MigrationsAssembly("Sportarr.Migrations.Postgres"));
            }
            else
            {
                // Default migrations assembly (Sportarr.Data, where SportarrDbContext and
                // the SQLite migration history both live) - no override needed.
                // Default Timeout maps to SQLite's busy handler: a writer that
                // meets a locked database waits up to this long for the lock
                // instead of failing instantly with 'database is locked'. WAL
                // (set at startup) removes most reader/writer contention; this
                // covers the writer-vs-writer case that remains, e.g. a sync
                // committing thousands of rows while the DVR or task queue
                // needs a status write.
                options.UseSqlite($"Data Source={dbPath};Default Timeout=30");
            }
        }

        services.AddDbContext<SportarrDbContext>(options =>
        {
            ConfigureProvider(options);
            options.AddInterceptors(commandCounter)
                   .ConfigureWarnings(w => w
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.AmbientTransactionWarning)
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.FirstWithoutOrderByAndFilterWarning));
        });

        // No AddInterceptors here: EF merges every options configuration
        // registered for the same context type, so the AddDbContext call
        // above already attaches the counter to factory-created contexts
        // too. Registering it in both lambdas made the interceptor fire
        // twice per command — the first [Sync Metrics] baselines showed
        // every per-shape count even, including queries that run once.
        services.AddDbContextFactory<SportarrDbContext>(options =>
        {
            ConfigureProvider(options);
            options.ConfigureWarnings(w => w
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.AmbientTransactionWarning)
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)
                       .Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.FirstWithoutOrderByAndFilterWarning));
        }, ServiceLifetime.Scoped);

        return services;
    }

    public static IServiceCollection AddSportarrCors(this IServiceCollection services, IHostEnvironment environment)
    {
        services.AddCors(options =>
        {
            // Production has no default policy. The UI is served from the
            // same origin, and the dev server reaches the API through its
            // proxy, so no other origin needs credentialed access.
            if (environment.IsDevelopment())
            {
                options.AddDefaultPolicy(policy =>
                    policy.AllowAnyOrigin()
                          .AllowAnyMethod()
                          .AllowAnyHeader());
            }

            // Permissive policy for the few public, unauthenticated endpoints
            // that media-server plugin config pages probe cross-origin from the
            // browser — e.g. the Jellyfin/Emby/Plex "Test Connection" button
            // fetching /api/health from the media server's own web UI, which is
            // a different origin/port than the Sportarr instance. Production
            // has no default policy for other origins, so that fetch was
            // blocked by CORS even though the configured URL was reachable (the
            // plugin itself works, since it calls server-to-server with no CORS).
            // No credentials, and applied only to specific endpoints via
            // RequireCors, so this does not widen the authenticated API surface.
            options.AddPolicy(PublicProbeCorsPolicy, policy =>
                policy.AllowAnyOrigin()
                      .AllowAnyMethod()
                      .AllowAnyHeader());
        });

        return services;
    }

    // The person who runs the server sets HTTP_PROXY or HTTPS_PROXY, so the
    // proxy can be on a private network. Through a proxy, the connection goes
    // to the proxy only. The guard cannot see the image host, and the proxy
    // decides where it connects.
    private static ValueTask<Stream> ConnectMetadataImageAsync(SocketsHttpConnectionContext context, CancellationToken ct) =>
        IsProxyEndpoint(HttpClient.DefaultProxy, context.InitialRequestMessage.RequestUri, context.DnsEndPoint)
            ? ConnectDirectAsync(context.DnsEndPoint, ct)
            : Sportarr.Api.Helpers.SsrfGuard.ConnectValidatedAsync(context.DnsEndPoint, ct);

    internal static bool IsProxyEndpoint(System.Net.IWebProxy? proxy, Uri? target, System.Net.DnsEndPoint endpoint)
    {
        if (proxy == null || target == null || proxy.IsBypassed(target))
            return false;

        var proxyUri = proxy.GetProxy(target);
        return proxyUri != null &&
               proxyUri != target &&
               string.Equals(proxyUri.Host.Trim('[', ']'), endpoint.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) &&
               proxyUri.Port == endpoint.Port;
    }

    private static async ValueTask<Stream> ConnectDirectAsync(System.Net.DnsEndPoint endpoint, CancellationToken ct)
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void ConfigureTorrentResolverClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        // A torrent file is small. This caps any read that buffers the body.
        client.MaxResponseContentBufferSize = 20L * 1024 * 1024;
    }

    public static IServiceCollection AddSportarrSwagger(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen();
        return services;
    }

    public static IServiceCollection AddSportarrValidation(this IServiceCollection services)
    {
        // Register all FluentValidation validators in the assembly.
        services.AddValidatorsFromAssembly(typeof(LoginRequestValidator).Assembly);
        return services;
    }
}
