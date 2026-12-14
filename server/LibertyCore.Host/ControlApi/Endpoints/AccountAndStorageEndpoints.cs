using System.Text;
using LibertyCore.ControlApi.Configuration;
using Microsoft.Extensions.Options;

namespace LibertyCore.ControlApi.Endpoints;

/// <summary>
/// Minimal API handlers for verified Phase 3 account profile, cloud settings storage,
/// and Firehose telemetry endpoints (api.g.nc.com and kilchoman.ncsoft.com).
/// </summary>
public static class AccountAndStorageEndpoints
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static WebApplication MapAccountAndStorageEndpoints(this WebApplication app)
    {
        // Verified via captures/http_control_20261205.log & TL.log (18.00.51:138):
        // GET https://api.g.nc.com/account/v1.0/me/user_credentials
        app.MapGet("/account/v1.0/me/user_credentials", (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory) =>
        {
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Account");
            logger.LogInformation(
                "Account credentials GET /account/v1.0/me/user_credentials reqId={ReqId}, deviceTag={DeviceTag}.",
                httpRequest.Headers["NCSDK-ReqId"].ToString(),
                httpRequest.Headers["Device-Tag"].ToString());

            // Verified via TL.log: Field user_credentials was not found / expected Array.
            // TODO: Unverified wire field - element schema when non-empty is pending live capture.
            return Results.Ok(new
            {
                user_credentials = Array.Empty<object>()
            });
        });

        // Verified via captures/http_control_20261205.log & TL.log (18.00.51:205):
        // GET https://api.g.nc.com/account/v1.0/me/Country
        app.MapGet("/account/v1.0/me/Country", (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory) =>
        {
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Account");
            logger.LogInformation(
                "Account country GET /account/v1.0/me/Country reqId={ReqId}, deviceTag={DeviceTag}.",
                httpRequest.Headers["NCSDK-ReqId"].ToString(),
                httpRequest.Headers["Device-Tag"].ToString());

            // Verified via TL.log: Field country_code was not found / expected String.
            return Results.Ok(new
            {
                country_code = "AU"
            });
        });

        // Verified via captures/http_control_20261205.log:
        // GET https://api.g.nc.com/storage/v1.0/buckets/{bucketName}
        app.MapGet("/storage/v1.0/buckets/{bucketName}", (
            string bucketName,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory) =>
        {
            if (!TrySanitizeSegment(bucketName, out string safeBucket))
            {
                return Results.BadRequest();
            }

            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string bucketDir = Path.Combine(capturesDir, "storage", safeBucket);
            Directory.CreateDirectory(bucketDir);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Storage");
            logger.LogInformation(
                "Cloud storage GET /storage/v1.0/buckets/{BucketName} (local dir ready).",
                safeBucket);

            // TODO: Unverified wire field - empty JSON object accepted cleanly with zero LogJson errors.
            return Results.Content("{}", "application/json");
        });

        // Verified via captures/http_control_20261205.log:
        // GET https://api.g.nc.com/storage/v1.0/buckets/{bucketName}/objects/{objectKey}
        app.MapGet("/storage/v1.0/buckets/{bucketName}/objects/{objectKey}", async (
            string bucketName,
            string objectKey,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!TrySanitizeSegment(bucketName, out string safeBucket)
                || !TrySanitizeSegment(objectKey, out string safeKey))
            {
                return Results.BadRequest();
            }

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Storage");
            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string objectPath = Path.Combine(capturesDir, "storage", safeBucket, $"{safeKey.ToLowerInvariant()}.json");

            if (File.Exists(objectPath))
            {
                string json = await File.ReadAllTextAsync(objectPath, Utf8NoBom, cancellationToken);
                logger.LogInformation(
                    "Cloud storage GET {Bucket}/{Key} served cached object ({ByteCount} chars).",
                    safeBucket,
                    safeKey,
                    json.Length);
                return Results.Content(json, "application/json");
            }

            logger.LogInformation(
                "Cloud storage GET {Bucket}/{Key} (no local object yet); returning empty {{}}.",
                safeBucket,
                safeKey);
            return Results.Content("{}", "application/json");
        });

        // Verified via captures/http_control_20261205.log:
        // PUT https://api.g.nc.com/storage/v1.0/buckets/{bucketName}/objects/{objectKey}
        app.MapPut("/storage/v1.0/buckets/{bucketName}/objects/{objectKey}", async (
            string bucketName,
            string objectKey,
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!TrySanitizeSegment(bucketName, out string safeBucket)
                || !TrySanitizeSegment(objectKey, out string safeKey))
            {
                return Results.BadRequest();
            }

            byte[] payloadBytes = await ReadRequestBytesAsync(httpRequest.Body, cancellationToken);
            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string bucketDir = Path.Combine(capturesDir, "storage", safeBucket);
            Directory.CreateDirectory(bucketDir);

            string objectPath = Path.Combine(bucketDir, $"{safeKey.ToLowerInvariant()}.json");
            await File.WriteAllBytesAsync(objectPath, payloadBytes, cancellationToken);

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Storage");
            logger.LogInformation(
                "Cloud storage PUT {Bucket}/{Key} persisted {ByteCount} bytes to {ObjectPath}.",
                safeBucket,
                safeKey,
                payloadBytes.Length,
                objectPath);

            // TODO: Unverified wire field - empty JSON object accepted cleanly after PUT.
            return Results.Content("{}", "application/json");
        });

        // Verified via captures/http_control_20261205.log (line 38591):
        // GET https://api.g.nc.com/mpay/v1.0/payments/rebilling/count
        app.MapGet("/mpay/v1.0/payments/rebilling/count", (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory) =>
        {
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Account");
            logger.LogInformation(
                "Payment rebilling count GET /mpay/v1.0/payments/rebilling/count reqId={ReqId}.",
                httpRequest.Headers["NCSDK-ReqId"].ToString());

            // TODO: Unverified wire field - empty JSON object accepted cleanly with zero LogJson errors.
            return Results.Content("{}", "application/json");
        });

        // Verified via captures/http_control_20261205.log (line 38611):
        // GET https://api.g.nc.com/conti-view/v1.0/contents/tlglobal/tl-ignore-steam-dlc?lang=ko-KR
        app.MapGet("/conti-view/v1.0/contents/{gameCode}/{contentKey}", (
            string gameCode,
            string contentKey,
            string? lang,
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory) =>
        {
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Account");
            logger.LogInformation(
                "Content view GET /conti-view/v1.0/contents/{GameCode}/{ContentKey} lang={Lang}, reqId={ReqId}.",
                gameCode,
                contentKey,
                lang ?? "<none>",
                httpRequest.Headers["NCSDK-ReqId"].ToString());

            // TODO: Unverified wire field - return empty JSON until live XML/DOM schema is captured.
            return Results.Content("{}", "application/json");
        });

        // Verified via captures/http_control_20261205.log (~19:38 character creation run):
        // POST https://api.g.nc.com/mobile_warehouse/v1.0/my/items
        app.MapPost("/mobile_warehouse/v1.0/my/items", async (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            byte[] body = await ReadRequestBytesAsync(httpRequest.Body, cancellationToken);
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Account");
            logger.LogInformation(
                "Mobile warehouse POST /mobile_warehouse/v1.0/my/items reqId={ReqId}, body={Body}.",
                httpRequest.Headers["NCSDK-ReqId"].ToString(),
                Utf8NoBom.GetString(body));

            // TODO: Unverified wire field - TL.exe expects params as a JSON object ({}) cleanly.
            return Results.Ok(new
            {
                @params = new { },
                items = Array.Empty<object>()
            });
        });

        // Verified via captures/http_control_20261213.log (23:06:49) & TL.log LogJson errors:
        // GET https://api.g.nc.com/virtual_currency/v2.0/me/balances?currency_group_id=73|197|157
        app.MapGet("/virtual_currency/v2.0/me/balances", (HttpRequest httpRequest) =>
        {
            int groupId = int.TryParse(httpRequest.Query["currency_group_id"].FirstOrDefault(), out int parsed) ? parsed : 0;
            return Results.Ok(new
            {
                currency_group_id = groupId,
                balance_info_list = Array.Empty<object>()
            });
        });

        // Verified via captures/http_control_20261213.log (23:06:49) & TL.log LogJson errors:
        // GET https://api.g.nc.com/trade/v1.0/me/sales_or_earnings?game_server_id=50005&char_key=...
        app.MapGet("/trade/v1.0/me/sales_or_earnings", () =>
            Results.Ok(new
            {
                sum_earnings = 0,
                total_count = 0,
                sales = Array.Empty<object>(),
                earnings = Array.Empty<object>()
            }));

        // Verified via captures/http_control_20261213.log (23:06:49):
        // GET https://api.g.nc.com/trade/v1.0/me/favorites?game_server_id=50005&char_key=...
        app.MapGet("/trade/v1.0/me/favorites", () =>
            Results.Ok(new
            {
                total_count = 0,
                favorites = Array.Empty<object>(),
                items = Array.Empty<object>()
            }));

        // Verified via captures/http_control_20261213.log:
        // POST https://api.g.nc.com/fizz/v2.0/tokens {"bucket_name":"profileimage"}
        app.MapPost("/fizz/v2.0/tokens", async (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            byte[] body = await ReadRequestBytesAsync(httpRequest.Body, cancellationToken);
            string bodyText = Utf8NoBom.GetString(body);
            string bucketName = "profileimage";
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(bodyText);
                if (doc.RootElement.TryGetProperty("bucket_name", out var bn) && bn.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    bucketName = bn.GetString() ?? "profileimage";
                }
            }
            catch
            {
                // Ignore malformed JSON and default to profileimage.
            }

            string token = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string host = string.IsNullOrWhiteSpace(httpRequest.Host.Value) ? "api.g.nc.com" : httpRequest.Host.Value;
            string uploadUrl = $"https://{host}/fizz/v2.0/files";

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.ProfileImage");
            logger.LogInformation(
                "Fizz token POST /fizz/v2.0/tokens bucket={BucketName}, reqId={ReqId} -> issued local upload token.",
                bucketName,
                httpRequest.Headers["NCSDK-ReqId"].ToString());

            // TODO: Unverified wire field - confirm exact NCMop Fizz token keys from TL.log if client expects a specific alias.
            return Results.Ok(new
            {
                bucket_name = bucketName,
                token,
                access_token = token,
                upload_token = token,
                upload_url = uploadUrl,
                url = uploadUrl,
                expires_in = 3600
            });
        });

        // Local Fizz / ProfileImage binary upload handler (accepts raw PNG/JPEG or multipart/form-data).
        async Task<IResult> HandlePortraitUploadAsync(
            string? userId,
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken)
        {
            string rawUser = !string.IsNullOrWhiteSpace(userId)
                ? userId
                : httpRequest.Query["user_id"].FirstOrDefault() ?? "default";
            string rawServer = httpRequest.Query["game_server_key"].FirstOrDefault() ?? "0";
            string rawChar = httpRequest.Query["char_key"].FirstOrDefault() ?? "0";

            if (!TrySanitizeSegment(rawUser, out string safeUser)
                || !TrySanitizeSegment(rawServer, out string safeServer)
                || !TrySanitizeSegment(rawChar, out string safeChar))
            {
                return Results.BadRequest();
            }

            byte[] imageBytes;
            if (httpRequest.HasFormContentType)
            {
                IFormCollection form = await httpRequest.ReadFormAsync(cancellationToken);
                IFormFile? file = form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                {
                    return Results.BadRequest();
                }

                await using Stream fileStream = file.OpenReadStream();
                imageBytes = await ReadRequestBytesAsync(fileStream, cancellationToken);
            }
            else
            {
                imageBytes = await ReadRequestBytesAsync(httpRequest.Body, cancellationToken);
            }

            if (imageBytes.Length == 0)
            {
                return Results.BadRequest();
            }

            bool isJpeg = imageBytes.Length >= 3 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8 && imageBytes[2] == 0xFF;
            string ext = isJpeg ? "jpg" : "png";
            string fileName = $"{safeUser}_{safeServer}_{safeChar}.{ext}";
            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string portraitDir = Path.Combine(capturesDir, "profileimages");
            Directory.CreateDirectory(portraitDir);

            // Remove stale alternate extension for the same character key so GET always picks the latest upload.
            string altPath = Path.Combine(portraitDir, $"{safeUser}_{safeServer}_{safeChar}.{(isJpeg ? "png" : "jpg")}");
            if (File.Exists(altPath))
            {
                File.Delete(altPath);
            }

            string targetPath = Path.Combine(portraitDir, fileName);
            await File.WriteAllBytesAsync(targetPath, imageBytes, cancellationToken);

            string host = string.IsNullOrWhiteSpace(httpRequest.Host.Value) ? "api.g.nc.com" : httpRequest.Host.Value;
            string imageUrl = $"https://{host}/profileimage/v1.0/files/{fileName}";

            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.ProfileImage");
            logger.LogInformation(
                "ProfileImage upload persisted {ByteCount} bytes to {Path} -> {Url}.",
                imageBytes.Length,
                targetPath,
                imageUrl);

            // TODO: Unverified wire field - confirm exact upload ack keys from TL.log if client expects a specific alias.
            return Results.Ok(new
            {
                file_id = fileName,
                image_url = imageUrl,
                profile_image_url = imageUrl,
                normal_image_url = imageUrl,
                small_image_url = imageUrl,
                large_image_url = imageUrl,
                url = imageUrl
            });
        }

        app.MapPost("/fizz/v2.0/files", (
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
            HandlePortraitUploadAsync(null, httpRequest, options, loggerFactory, cancellationToken));

        app.MapPut("/fizz/v2.0/files", (
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
            HandlePortraitUploadAsync(null, httpRequest, options, loggerFactory, cancellationToken));

        app.MapPost("/profileimage/v1.0/game_profile_images/{userId}", (
            string userId,
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
            HandlePortraitUploadAsync(userId, httpRequest, options, loggerFactory, cancellationToken));

        app.MapPut("/profileimage/v1.0/game_profile_images/{userId}", (
            string userId,
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
            HandlePortraitUploadAsync(userId, httpRequest, options, loggerFactory, cancellationToken));

        // Verified via captures/http_control_20261213.log:
        // GET https://api.g.nc.com/profileimage/v1.0/game_profile_images/{userId}?game_server_key=0&char_key=441197502&image_size=normal
        app.MapGet("/profileimage/v1.0/game_profile_images/{userId}", (
            string userId,
            HttpRequest httpRequest,
            IOptions<ControlApiOptions> options,
            ILoggerFactory loggerFactory) =>
        {
            string rawServer = httpRequest.Query["game_server_key"].FirstOrDefault() ?? "0";
            string rawChar = httpRequest.Query["char_key"].FirstOrDefault() ?? "0";
            string imageSize = httpRequest.Query["image_size"].FirstOrDefault() ?? "normal";

            if (!TrySanitizeSegment(userId, out string safeUser)
                || !TrySanitizeSegment(rawServer, out string safeServer)
                || !TrySanitizeSegment(rawChar, out string safeChar))
            {
                return Results.BadRequest();
            }

            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string portraitDir = Path.Combine(capturesDir, "profileimages");
            string[] candidates =
            [
                $"{safeUser}_{safeServer}_{safeChar}.png",
                $"{safeUser}_{safeServer}_{safeChar}.jpg",
                $"{safeUser}_0_{safeChar}.png",
                $"{safeUser}_0_{safeChar}.jpg",
                $"{safeUser}_0_0.png",
                $"{safeUser}_0_0.jpg"
            ];

            string? matchedFile = candidates.FirstOrDefault(c => File.Exists(Path.Combine(portraitDir, c)));
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.ProfileImage");

            if (matchedFile is null)
            {
                logger.LogDebug(
                    "ProfileImage GET {UserId} (server={Server}, char={Char}, size={Size}) -> no local portrait yet.",
                    safeUser,
                    safeServer,
                    safeChar,
                    imageSize);
                return Results.Content("{}", "application/json");
            }

            string host = string.IsNullOrWhiteSpace(httpRequest.Host.Value) ? "api.g.nc.com" : httpRequest.Host.Value;
            string imageUrl = $"https://{host}/profileimage/v1.0/files/{matchedFile}";
            logger.LogInformation(
                "ProfileImage GET {UserId} (server={Server}, char={Char}, size={Size}) -> {Url}.",
                safeUser,
                safeServer,
                safeChar,
                imageSize,
                imageUrl);

            // TODO: Unverified wire field - confirm exact NCMop GET response property name from TL.log.
            return Results.Ok(new
            {
                user_id = safeUser,
                game_server_key = safeServer,
                char_key = safeChar,
                image_size = imageSize,
                image_url = imageUrl,
                profile_image_url = imageUrl,
                normal_image_url = imageUrl,
                small_image_url = imageUrl,
                large_image_url = imageUrl,
                url = imageUrl
            });
        });

        app.MapGet("/profileimage/v1.0/files/{fileName}", (
            string fileName,
            IOptions<ControlApiOptions> options) =>
        {
            if (!TrySanitizeSegment(fileName, out string safeFile))
            {
                return Results.BadRequest();
            }

            string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.Value.CapturesDirectory);
            string fullPath = Path.Combine(capturesDir, "profileimages", safeFile);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound();
            }

            string contentType = safeFile.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : "image/png";
            return Results.File(fullPath, contentType);
        });

        // Verified via captures/http_control_20261205.log (line 1801):
        // POST https://kilchoman.ncsoft.com/ (X-Amz-Target: Firehose_20150804.PutRecord)
        app.MapPost("/", (
            HttpRequest httpRequest,
            ILoggerFactory loggerFactory) =>
        {
            ILogger logger = loggerFactory.CreateLogger("LibertyCore.ControlApi.Telemetry");
            logger.LogInformation(
                "Accepted Firehose POST https://{Host}/ Target={Target} ({ContentLength} bytes).",
                httpRequest.Host.Value,
                httpRequest.Headers["X-Amz-Target"].ToString(),
                httpRequest.ContentLength ?? 0);

            return Results.Ok(new
            {
                RecordId = Guid.NewGuid().ToString("N")
            });
        });

        return app;
    }

    private static bool TrySanitizeSegment(string raw, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Contains('/')
            || raw.Contains('\\')
            || raw.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        sanitized = sb.ToString();
        return !string.IsNullOrWhiteSpace(sanitized) && !sanitized.All(c => c == '.');
    }

    private static async Task<byte[]> ReadRequestBytesAsync(
        Stream bodyStream,
        CancellationToken cancellationToken)
    {
        if (!bodyStream.CanRead)
        {
            return [];
        }

        if (bodyStream.CanSeek)
        {
            bodyStream.Position = 0;
        }

        using var ms = new MemoryStream();
        await bodyStream.CopyToAsync(ms, cancellationToken);

        if (bodyStream.CanSeek)
        {
            bodyStream.Position = 0;
        }

        return ms.ToArray();
    }
}
