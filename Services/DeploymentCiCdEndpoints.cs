using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace PosLicenseServer.Services;

public record DeploymentTargetDto(
    long Id,
    string Name,
    string Provider,
    string TargetApiUrl,
    string TargetLicenseUrl,
    string GitRepo,
    string GitBranch,
    string HealthCheckPath,
    string? RenderServiceId,
    string? TargetDbHost,
    string? DeployHookUrl,
    string? RenderApiKey,
    string? Notes,
    bool IsActive);

public record RenderInspectCustomRequest(string RenderApiKey, string? Label);

public static class DeploymentCiCdEndpoints
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static async Task EnsureDeploymentSchemaAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        const string sql = """
            CREATE TABLE IF NOT EXISTS DeploymentTargets (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                Provider TEXT NOT NULL DEFAULT 'Render',
                TargetApiUrl TEXT NOT NULL DEFAULT '',
                TargetLicenseUrl TEXT NOT NULL DEFAULT '',
                GitRepo TEXT NOT NULL DEFAULT 'abhishekmahant89/korbian-hotel-api-deploy',
                GitBranch TEXT NOT NULL DEFAULT 'main',
                HealthCheckPath TEXT NOT NULL DEFAULT '/health/database',
                RenderServiceId TEXT,
                TargetDbHost TEXT,
                EncryptedDeployHookUrl TEXT,
                EncryptedRenderApiKey TEXT,
                Notes TEXT,
                IsActive INTEGER NOT NULL DEFAULT 1,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DeploymentLogs (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TargetId INTEGER,
                TargetName TEXT NOT NULL DEFAULT '',
                Action TEXT NOT NULL,
                Status TEXT NOT NULL,
                HttpStatus INTEGER,
                DurationMs INTEGER DEFAULT 0,
                Message TEXT,
                CreatedAtUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_deploylogs_created ON DeploymentLogs(CreatedAtUtc DESC);
            """;
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public static void MapDeploymentCiCdEndpoints(this WebApplication app, string dbPath)
    {
        string connStr = $"Data Source={dbPath}";

        // 1. List deployment targets (secrets NEVER returned plaintext)
        app.MapGet("/api/deploy/targets", async (HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            var list = new List<object>();
            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new SqliteCommand("""
                SELECT Id, Name, Provider, TargetApiUrl, TargetLicenseUrl, GitRepo, GitBranch,
                       HealthCheckPath, RenderServiceId, TargetDbHost,
                       EncryptedDeployHookUrl, EncryptedRenderApiKey, Notes, IsActive, UpdatedAtUtc
                FROM DeploymentTargets
                ORDER BY IsActive DESC, Id DESC;
                """, conn);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                list.Add(new
                {
                    id = rdr.GetInt64(0),
                    name = rdr.GetString(1),
                    provider = rdr.GetString(2),
                    targetApiUrl = rdr.GetString(3),
                    targetLicenseUrl = rdr.GetString(4),
                    gitRepo = rdr.GetString(5),
                    gitBranch = rdr.GetString(6),
                    healthCheckPath = rdr.GetString(7),
                    renderServiceId = rdr.IsDBNull(8) ? "" : rdr.GetString(8),
                    targetDbHost = rdr.IsDBNull(9) ? "" : rdr.GetString(9),
                    hasDeployHook = !rdr.IsDBNull(10) && !string.IsNullOrEmpty(rdr.GetString(10)),
                    hasRenderApiKey = !rdr.IsDBNull(11) && !string.IsNullOrEmpty(rdr.GetString(11)),
                    notes = rdr.IsDBNull(12) ? "" : rdr.GetString(12),
                    isActive = rdr.GetInt32(13) == 1,
                    updatedAtUtc = rdr.GetString(14)
                });
            }
            return Results.Ok(new { success = true, count = list.Count, targets = list });
        });

        // 2. Create or update deployment target profile
        app.MapPost("/api/deploy/targets", async (HttpContext ctx, DeploymentTargetDto dto, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            if (string.IsNullOrWhiteSpace(dto.Name))
                return Results.BadRequest(new { success = false, error = "Target Name is required." });

            if (!string.IsNullOrWhiteSpace(dto.DeployHookUrl))
            {
                var hookCheck = await ValidatePublicHttpsUrlAsync(dto.DeployHookUrl.Trim());
                if (!hookCheck.Ok)
                    return Results.BadRequest(new { success = false, error = $"Invalid Deploy Hook URL: {hookCheck.Error}" });
            }

            if (!string.IsNullOrWhiteSpace(dto.TargetApiUrl))
            {
                var apiCheck = await ValidatePublicHttpsUrlAsync(dto.TargetApiUrl.Trim());
                if (!apiCheck.Ok)
                    return Results.BadRequest(new { success = false, error = $"Invalid Target API URL: {apiCheck.Error}" });
            }

            if (!string.IsNullOrWhiteSpace(dto.TargetLicenseUrl))
            {
                var licCheck = await ValidatePublicHttpsUrlAsync(dto.TargetLicenseUrl.Trim());
                if (!licCheck.Ok)
                    return Results.BadRequest(new { success = false, error = $"Invalid Target License URL: {licCheck.Error}" });
            }

            var key = DeriveKey(auth.Password!);
            string now = DateTime.UtcNow.ToString("o");
            string name = dto.Name.Trim();
            string provider = string.IsNullOrWhiteSpace(dto.Provider) ? "Render" : dto.Provider.Trim();
            string apiUrl = (dto.TargetApiUrl ?? "").Trim().TrimEnd('/');
            string licUrl = (dto.TargetLicenseUrl ?? "").Trim().TrimEnd('/');
            string repo = string.IsNullOrWhiteSpace(dto.GitRepo) ? "abhishekmahant89/korbian-hotel-api-deploy" : dto.GitRepo.Trim();
            string branch = string.IsNullOrWhiteSpace(dto.GitBranch) ? "main" : dto.GitBranch.Trim();
            string healthPath = string.IsNullOrWhiteSpace(dto.HealthCheckPath) ? "/health/database" : dto.HealthCheckPath.Trim();
            if (!healthPath.StartsWith('/')) healthPath = "/" + healthPath;

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);

            long savedId = dto.Id;
            if (dto.Id <= 0)
            {
                string encHook = string.IsNullOrWhiteSpace(dto.DeployHookUrl) ? "" : Encrypt(dto.DeployHookUrl.Trim(), key);
                string encApiKey = string.IsNullOrWhiteSpace(dto.RenderApiKey) ? "" : Encrypt(dto.RenderApiKey.Trim(), key);
                await using var cmd = new SqliteCommand("""
                    INSERT INTO DeploymentTargets (
                        Name, Provider, TargetApiUrl, TargetLicenseUrl, GitRepo, GitBranch,
                        HealthCheckPath, RenderServiceId, TargetDbHost,
                        EncryptedDeployHookUrl, EncryptedRenderApiKey, Notes, IsActive,
                        CreatedAtUtc, UpdatedAtUtc
                    ) VALUES (
                        @name, @prov, @api, @lic, @repo, @branch,
                        @hp, @rsid, @dbhost,
                        @ehook, @ekey, @notes, @active,
                        @now, @now
                    );
                    SELECT last_insert_rowid();
                    """, conn);
                cmd.Parameters.AddWithValue("@name", name);
                cmd.Parameters.AddWithValue("@prov", provider);
                cmd.Parameters.AddWithValue("@api", apiUrl);
                cmd.Parameters.AddWithValue("@lic", licUrl);
                cmd.Parameters.AddWithValue("@repo", repo);
                cmd.Parameters.AddWithValue("@branch", branch);
                cmd.Parameters.AddWithValue("@hp", healthPath);
                cmd.Parameters.AddWithValue("@rsid", (object?)dto.RenderServiceId?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@dbhost", (object?)dto.TargetDbHost?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ehook", encHook);
                cmd.Parameters.AddWithValue("@ekey", encApiKey);
                cmd.Parameters.AddWithValue("@notes", (object?)dto.Notes?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@active", dto.IsActive ? 1 : 0);
                cmd.Parameters.AddWithValue("@now", now);
                savedId = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            }
            else
            {
                string? existingHook = null;
                string? existingKey = null;
                await using (var q = new SqliteCommand("SELECT EncryptedDeployHookUrl, EncryptedRenderApiKey FROM DeploymentTargets WHERE Id=@id;", conn))
                {
                    q.Parameters.AddWithValue("@id", dto.Id);
                    await using var r = await q.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct))
                        return Results.NotFound(new { success = false, error = "Target not found." });
                    existingHook = r.IsDBNull(0) ? "" : r.GetString(0);
                    existingKey = r.IsDBNull(1) ? "" : r.GetString(1);
                }

                string encHook = string.IsNullOrWhiteSpace(dto.DeployHookUrl) ? (existingHook ?? "") : Encrypt(dto.DeployHookUrl.Trim(), key);
                string encApiKey = string.IsNullOrWhiteSpace(dto.RenderApiKey) ? (existingKey ?? "") : Encrypt(dto.RenderApiKey.Trim(), key);

                await using var cmd = new SqliteCommand("""
                    UPDATE DeploymentTargets SET
                        Name=@name, Provider=@prov, TargetApiUrl=@api, TargetLicenseUrl=@lic,
                        GitRepo=@repo, GitBranch=@branch, HealthCheckPath=@hp,
                        RenderServiceId=@rsid, TargetDbHost=@dbhost,
                        EncryptedDeployHookUrl=@ehook, EncryptedRenderApiKey=@ekey,
                        Notes=@notes, IsActive=@active, UpdatedAtUtc=@now
                    WHERE Id=@id;
                    """, conn);
                cmd.Parameters.AddWithValue("@id", dto.Id);
                cmd.Parameters.AddWithValue("@name", name);
                cmd.Parameters.AddWithValue("@prov", provider);
                cmd.Parameters.AddWithValue("@api", apiUrl);
                cmd.Parameters.AddWithValue("@lic", licUrl);
                cmd.Parameters.AddWithValue("@repo", repo);
                cmd.Parameters.AddWithValue("@branch", branch);
                cmd.Parameters.AddWithValue("@hp", healthPath);
                cmd.Parameters.AddWithValue("@rsid", (object?)dto.RenderServiceId?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@dbhost", (object?)dto.TargetDbHost?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ehook", encHook);
                cmd.Parameters.AddWithValue("@ekey", encApiKey);
                cmd.Parameters.AddWithValue("@notes", (object?)dto.Notes?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@active", dto.IsActive ? 1 : 0);
                cmd.Parameters.AddWithValue("@now", now);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await AddLogAsync(conn, savedId, name, "SaveTarget", "Success", null, 0, $"Saved {provider} profile ({repo}@{branch})", ct);
            return Results.Ok(new { success = true, id = savedId, message = $"Saved target '{name}'." });
        });

        // 3. Delete target profile
        app.MapDelete("/api/deploy/targets/{id:long}", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);
            string targetName = $"#{id}";
            await using (var q = new SqliteCommand("SELECT Name FROM DeploymentTargets WHERE Id=@id;", conn))
            {
                q.Parameters.AddWithValue("@id", id);
                var val = await q.ExecuteScalarAsync(ct);
                if (val == null) return Results.NotFound(new { success = false, error = "Target not found." });
                targetName = val.ToString() ?? targetName;
            }
            await using (var del = new SqliteCommand("DELETE FROM DeploymentTargets WHERE Id=@id;", conn))
            {
                del.Parameters.AddWithValue("@id", id);
                await del.ExecuteNonQueryAsync(ct);
            }
            await AddLogAsync(conn, id, targetName, "DeleteTarget", "Info", null, 0, "Target profile deleted.", ct);
            return Results.Ok(new { success = true });
        });

        // 4. Trigger real auto-deploy (Render API OR Deploy Hook webhook)
        app.MapPost("/api/deploy/targets/{id:long}/trigger", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            var target = await GetTargetRawAsync(connStr, id, ct);
            if (target == null) return Results.NotFound(new { success = false, error = "Target not found." });

            var key = DeriveKey(auth.Password!);
            string hookUrl = SafeDecrypt(target.EncryptedHook, key);
            string renderKey = SafeDecrypt(target.EncryptedRenderKey, key);
            string renderServiceId = target.RenderServiceId ?? "";

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);
            var sw = Stopwatch.StartNew();

            try
            {
                HttpResponseMessage resp;
                string methodLabel;

                if (!string.IsNullOrWhiteSpace(renderKey) && !string.IsNullOrWhiteSpace(renderServiceId))
                {
                    if (renderKey.StartsWith("[DecryptError"))
                        return Results.BadRequest(new { success = false, error = "Stored Render API key could not be decrypted. Re-enter and save it." });

                    methodLabel = $"Render API ({renderServiceId})";
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.render.com/v1/services/{Uri.EscapeDataString(renderServiceId.Trim())}/deploys");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", renderKey.Trim());
                    req.Content = new StringContent("{\"clearCache\":\"do_not_clear\"}", Encoding.UTF8, "application/json");
                    resp = await _http.SendAsync(req, ct);
                }
                else if (!string.IsNullOrWhiteSpace(hookUrl))
                {
                    if (hookUrl.StartsWith("[DecryptError"))
                        return Results.BadRequest(new { success = false, error = "Stored Deploy Hook URL could not be decrypted. Re-enter and save it." });

                    var check = await ValidatePublicHttpsUrlAsync(hookUrl.Trim());
                    if (!check.Ok)
                        return Results.BadRequest(new { success = false, error = check.Error });

                    methodLabel = "Deploy Hook Webhook";
                    resp = await _http.PostAsync(hookUrl.Trim(), new StringContent("{}", Encoding.UTF8, "application/json"), ct);
                }
                else
                {
                    return Results.BadRequest(new { success = false, error = "No Deploy Hook URL or Render API Key + Service ID configured for this target." });
                }

                sw.Stop();
                string body = await resp.Content.ReadAsStringAsync(ct);
                string summary = body.Length > 300 ? body[..300] : body;
                string status = resp.IsSuccessStatusCode ? "Success" : "Failed";
                string msg = $"{methodLabel} → HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds}ms). {summary}";

                await AddLogAsync(conn, id, target.Name, "TriggerDeploy", status, (int)resp.StatusCode, sw.ElapsedMilliseconds, msg, ct);
                return Results.Ok(new
                {
                    success = resp.IsSuccessStatusCode,
                    httpStatus = (int)resp.StatusCode,
                    durationMs = sw.ElapsedMilliseconds,
                    method = methodLabel,
                    responsePreview = summary
                });
            }
            catch (Exception ex)
            {
                sw.Stop();
                await AddLogAsync(conn, id, target.Name, "TriggerDeploy", "Failed", null, sw.ElapsedMilliseconds, ex.Message, ct);
                return Results.Json(new { success = false, error = ex.Message }, statusCode: 502);
            }
        });

        // 5. Real live health check on target API & License Hub URLs
        app.MapPost("/api/deploy/targets/{id:long}/health", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            var target = await GetTargetRawAsync(connStr, id, ct);
            if (target == null) return Results.NotFound(new { success = false, error = "Target not found." });

            var checks = new List<object>();
            var overallOk = true;
            var totalMs = 0L;

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);

            if (!string.IsNullOrWhiteSpace(target.TargetApiUrl))
            {
                var url = target.TargetApiUrl.TrimEnd('/') + target.HealthCheckPath;
                var check = await RunHealthProbeAsync("API Health", url, ct);
                checks.Add(check);
                overallOk &= check.ok;
                totalMs += check.durationMs;
            }
            if (!string.IsNullOrWhiteSpace(target.TargetLicenseUrl))
            {
                var url = target.TargetLicenseUrl.TrimEnd('/') + "/api/license/clients";
                var check = await RunHealthProbeAsync("License Hub", url, ct);
                checks.Add(check);
                overallOk &= check.ok;
                totalMs += check.durationMs;
            }

            if (checks.Count == 0)
                return Results.BadRequest(new { success = false, error = "Add at least a Target API URL or Target License URL." });

            await AddLogAsync(conn, id, target.Name, "HealthCheck", overallOk ? "Success" : "Failed", null, totalMs,
                JsonSerializer.Serialize(checks), ct);

            return Results.Ok(new { success = overallOk, checks });
        });

        // 6. Generate pre-filled Migration + CI/CD scripts (pg_dump, docker-compose, GitHub Actions, DNS checklist)
        app.MapGet("/api/deploy/targets/{id:long}/scripts", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            var target = await GetTargetRawAsync(connStr, id, ct);
            if (target == null) return Results.NotFound(new { success = false, error = "Target not found." });

            string repo = string.IsNullOrWhiteSpace(target.GitRepo) ? "abhishekmahant89/korbian-hotel-api-deploy" : target.GitRepo;
            string branch = string.IsNullOrWhiteSpace(target.GitBranch) ? "main" : target.GitBranch;
            string apiUrl = string.IsNullOrWhiteSpace(target.TargetApiUrl) ? "https://api.yourdomain.com" : target.TargetApiUrl;
            string licUrl = string.IsNullOrWhiteSpace(target.TargetLicenseUrl) ? "https://license.yourdomain.com" : target.TargetLicenseUrl;
            string dbHost = string.IsNullOrWhiteSpace(target.TargetDbHost) ? "NEW_POSTGRES_HOST" : target.TargetDbHost;

            string pgBash = $"""
                # 1. Backup from current Render PostgreSQL
                pg_dump "$RENDER_DATABASE_URL" --format=custom --no-owner --no-acl -f hotel_sync.dump

                # 2. Restore to new server ({dbHost})
                pg_restore --dbname="$NEW_DATABASE_URL" --no-owner --no-acl --clean --if-exists hotel_sync.dump

                # 3. Verify health on new server
                curl -sf "{apiUrl}{target.HealthCheckPath}"
                curl -sf "{licUrl}/api/license/clients"
                """;

            string pgPowerShell = $"""
                # 1. Backup from Render PostgreSQL
                pg_dump $env:RENDER_DATABASE_URL --format=custom --no-owner --no-acl -f hotel_sync.dump

                # 2. Restore to new server ({dbHost})
                pg_restore --dbname=$env:NEW_DATABASE_URL --no-owner --no-acl --clean --if-exists hotel_sync.dump

                # 3. Verify new server
                Invoke-RestMethod "{apiUrl}{target.HealthCheckPath}"
                Invoke-RestMethod "{licUrl}/api/license/clients"
                """;

            string dockerCompose = """
                services:
                  postgres:
                    image: postgres:16
                    restart: unless-stopped
                    environment:
                      POSTGRES_DB: hotel_sync
                      POSTGRES_USER: hotel_sync_user
                      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD}
                    volumes:
                      - pg_data:/var/lib/postgresql/data

                  korbian-api:
                    build: https://github.com/__REPO__.git#__BRANCH__
                    restart: unless-stopped
                    depends_on: [postgres]
                    ports: ["8080:8080"]
                    environment:
                      PORT: "8080"
                      DatabaseProvider: "Postgres"
                      ConnectionStrings__DefaultConnection: "Host=postgres;Port=5432;Database=hotel_sync;Username=hotel_sync_user;Password=${POSTGRES_PASSWORD}"
                      DATABASE_URL: "postgresql://hotel_sync_user:${POSTGRES_PASSWORD}@postgres:5432/hotel_sync"
                      DEVELOPER_MASTER_PASSWORD: ${DEVELOPER_MASTER_PASSWORD}
                      DEVELOPER_RECOVERY_KEY: ${DEVELOPER_RECOVERY_KEY}

                  license-hub:
                    build: https://github.com/abhishekmahant89/korbian-license-deploy.git#main
                    restart: unless-stopped
                    ports: ["5055:5055"]
                    environment:
                      PORT: "5055"
                      DATABASE_PATH: "/app/Data/licenses.db"
                    volumes:
                      - license_data:/app/Data

                volumes:
                  pg_data:
                  license_data:
                """.Replace("__REPO__", repo).Replace("__BRANCH__", branch);

            string ghaYml = """
                name: Auto Deploy (__NAME__)
                on:
                  push:
                    branches: ["__BRANCH__"]
                  workflow_dispatch:

                jobs:
                  deploy:
                    runs-on: ubuntu-latest
                    steps:
                      - name: Trigger Deploy Hook
                        env:
                          DEPLOY_HOOK_URL: ${{ secrets.DEPLOY_HOOK_URL }}
                        run: |
                          curl -fsSL -X POST "$DEPLOY_HOOK_URL"

                      - name: Wait & Verify Health
                        run: |
                          sleep 45
                          curl -fsSL "__HEALTH_URL__"
                """.Replace("__NAME__", target.Name).Replace("__BRANCH__", branch).Replace("__HEALTH_URL__", $"{apiUrl}{target.HealthCheckPath}");

            string dnsCutover = $"""
                Cloudflare DNS Cutover Checklist ({target.Name}):
                1. Keep Render live while testing {apiUrl} and {licUrl}.
                2. Lower DNS TTL to 1-5 minutes before switching.
                3. Point api.abhishekmahant.in -> {apiUrl.Replace("https://", "")}
                4. Point license.abhishekmahant.in -> {licUrl.Replace("https://", "")}
                5. Required Env Vars: DatabaseProvider, ConnectionStrings__DefaultConnection, DATABASE_URL, DEVELOPER_MASTER_PASSWORD (exact same value!), DEVELOPER_RECOVERY_KEY (if set).
                6. Monitor 24-48h before shutting down old Render instance.
                """;

            if (string.Equals(target.Provider, "MonsterASP", StringComparison.OrdinalIgnoreCase))
            {
                dnsCutover = $"""
                    MonsterASP.NET Deployment & DB Guide ({target.Name}):
                    1. Publish ASP.NET Core 10 app locally:
                       dotnet publish "D:\AspNetPostgres\MyApi\MyApi.csproj" -c Release -o publish
                    2. Upload publish\* via SFTP (Port 22, NOT FTP 21) to \wwwroot on your MonsterASP server (e.g. siteXXXXX.siteasp.net).
                    3. MonsterASP PostgreSQL connection string format (INTERNAL ONLY - works only from MonsterASP-hosted site):
                       Server={dbHost};Port=5432;Database=dbXXXXX;User Id=dbXXXXX;Password=YOUR_PASSWORD;
                    4. Database Restore on MonsterASP:
                       - Download .SQL backup from "PostgreSQL Backup & Restore" above.
                       - Import it in MonsterASP PostgreSQL WebAdmin (since dbXXXXX.databaseasp.net is internal-only).
                       - OR upload the .JSON backup through POST {apiUrl}/api/db-backup/restore after the API is live on MonsterASP.
                    5. Environment vars (web.config <environmentVariables> or MonsterASP panel):
                       DatabaseProvider=Postgres, ConnectionStrings__DefaultConnection, DEVELOPER_MASTER_PASSWORD (same value!).
                    6. Cloudflare DNS: Point api.abhishekmahant.in CNAME -> yoursite.runasp.net
                    """;

                pgPowerShell = $"""
                    # MonsterASP.NET SFTP Publish (Port 22 - Python paramiko or WinSCP)
                    dotnet publish "D:\AspNetPostgres\MyApi\MyApi.csproj" -c Release -o .\publish_monsterasp
                    # Then upload .\publish_monsterasp\* -> \wwwroot on siteXXXXX.siteasp.net (SFTP Port 22)
                    # Note: dbXXXXX.databaseasp.net is internal-only; use the built-in .SQL / .JSON Backup buttons above!
                    Invoke-RestMethod "{apiUrl}{target.HealthCheckPath}"
                    """;
            }

            return Results.Ok(new
            {
                success = true,
                targetName = target.Name,
                pgBash,
                pgPowerShell,
                dockerCompose,
                githubActionsYml = ghaYml,
                dnsCutover
            });
        });

        // 7. Deployment / Health / Audit Logs
        app.MapGet("/api/deploy/logs", async (HttpContext ctx, int? limit, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            int maxRows = Math.Clamp(limit ?? 50, 1, 200);
            var logs = new List<object>();

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = new SqliteCommand("""
                SELECT Id, TargetId, TargetName, Action, Status, HttpStatus, DurationMs, Message, CreatedAtUtc
                FROM DeploymentLogs
                ORDER BY Id DESC
                LIMIT @lim;
                """, conn);
            cmd.Parameters.AddWithValue("@lim", maxRows);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                logs.Add(new
                {
                    id = rdr.GetInt64(0),
                    targetId = rdr.IsDBNull(1) ? (long?)null : rdr.GetInt64(1),
                    targetName = rdr.GetString(2),
                    action = rdr.GetString(3),
                    status = rdr.GetString(4),
                    httpStatus = rdr.IsDBNull(5) ? (int?)null : rdr.GetInt32(5),
                    durationMs = rdr.GetInt64(6),
                    message = rdr.IsDBNull(7) ? "" : rdr.GetString(7),
                    createdAtUtc = rdr.GetString(8)
                });
            }
            return Results.Ok(new { success = true, count = logs.Count, logs });
        });

        // 8. Inspect saved Render target account (Web Services + PostgreSQL connection strings/passwords + Env Vars)
        app.MapPost("/api/deploy/targets/{id:long}/render-inspect", async (long id, HttpContext ctx, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);

            var target = await GetTargetRawAsync(connStr, id, ct);
            if (target == null) return Results.NotFound(new { success = false, error = "Target not found." });

            var key = DeriveKey(auth.Password!);
            string renderKey = SafeDecrypt(target.EncryptedRenderKey, key);
            if (string.IsNullOrWhiteSpace(renderKey))
                return Results.BadRequest(new { success = false, error = "No Render API Key saved on this target profile. Edit target and save its Render API Key first." });
            if (renderKey.StartsWith("[DecryptError"))
                return Results.BadRequest(new { success = false, error = "Saved Render API Key could not be decrypted. Re-enter and save it." });

            return await InspectRenderAccountAsync(connStr, id, target.Name, renderKey.Trim(), ct);
        });

        // 9. One-time inspect for Old or New Render Account without saving the API key
        app.MapPost("/api/deploy/render-inspect-custom", async (HttpContext ctx, RenderInspectCustomRequest req, CancellationToken ct) =>
        {
            var auth = await AuthorizeDeveloperAsync(ctx, ct);
            if (!auth.Ok) return Results.Json(new { success = false, error = auth.Error }, statusCode: auth.StatusCode);
            if (string.IsNullOrWhiteSpace(req.RenderApiKey))
                return Results.BadRequest(new { success = false, error = "Render API Key is required." });

            string label = string.IsNullOrWhiteSpace(req.Label) ? "Render Account" : req.Label.Trim();
            return await InspectRenderAccountAsync(connStr, null, label, req.RenderApiKey.Trim(), ct);
        });
    }

    private static async Task<IResult> InspectRenderAccountAsync(
        string connStr, long? targetId, string label, string renderApiKey, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Fetch Web Services
            var servicesJson = await RenderGetAsync("https://api.render.com/v1/services?limit=25", renderApiKey, ct);
            if (!servicesJson.Ok)
                return Results.Json(new { success = false, error = $"Render API /services failed (HTTP {servicesJson.StatusCode}): {servicesJson.Error}" }, statusCode: servicesJson.StatusCode == 401 ? 401 : 502);

            var services = new List<object>();
            int totalEnvCount = 0;

            using (var doc = JsonDocument.Parse(servicesJson.Body))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        var svc = entry.TryGetProperty("service", out var sProp) ? sProp : entry;
                        string sid = GetStr(svc, "id");
                        string sname = GetStr(svc, "name");
                        string stype = GetStr(svc, "type");
                        string repo = GetStr(svc, "repo");
                        string branch = GetStr(svc, "branch");
                        string suspended = GetStr(svc, "suspended");
                        string updatedAt = GetStr(svc, "updatedAt");
                        string url = "";
                        string region = "";
                        string plan = "";
                        if (svc.TryGetProperty("serviceDetails", out var det) && det.ValueKind == JsonValueKind.Object)
                        {
                            url = GetStr(det, "url");
                            region = GetStr(det, "region");
                            plan = GetStr(det, "plan");
                        }

                        var envVars = new List<object>();
                        if (!string.IsNullOrEmpty(sid))
                        {
                            var envResp = await RenderGetAsync($"https://api.render.com/v1/services/{Uri.EscapeDataString(sid)}/env-vars?limit=100", renderApiKey, ct);
                            if (envResp.Ok)
                            {
                                using var edoc = JsonDocument.Parse(envResp.Body);
                                if (edoc.RootElement.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var evEntry in edoc.RootElement.EnumerateArray())
                                    {
                                        var ev = evEntry.TryGetProperty("envVar", out var evProp) ? evProp : evEntry;
                                        envVars.Add(new
                                        {
                                            key = GetStr(ev, "key"),
                                            value = GetStr(ev, "value")
                                        });
                                        totalEnvCount++;
                                    }
                                }
                            }
                        }

                        services.Add(new
                        {
                            id = sid,
                            name = sname,
                            type = stype,
                            url,
                            repo,
                            branch,
                            region,
                            plan,
                            status = suspended.Equals("suspended", StringComparison.OrdinalIgnoreCase) ? "Suspended" : "Active",
                            updatedAt,
                            envVars
                        });
                    }
                }
            }

            // Fetch PostgreSQL Databases + Connection Strings/Passwords
            var databases = new List<object>();
            var pgJson = await RenderGetAsync("https://api.render.com/v1/postgres?limit=25", renderApiKey, ct);
            if (pgJson.Ok)
            {
                using var pdoc = JsonDocument.Parse(pgJson.Body);
                if (pdoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in pdoc.RootElement.EnumerateArray())
                    {
                        var pg = entry.TryGetProperty("postgres", out var pProp) ? pProp : entry;
                        string pid = GetStr(pg, "id");
                        string pname = GetStr(pg, "name");
                        string region = GetStr(pg, "region");
                        string plan = GetStr(pg, "plan");
                        string version = GetStr(pg, "version");
                        string status = GetStr(pg, "status");
                        string expiresAt = GetStr(pg, "expiresAt");
                        string dbName = GetStr(pg, "databaseName");
                        string dbUser = GetStr(pg, "databaseUser");

                        string internalUrl = "";
                        string externalUrl = "";
                        string psqlCmd = "";
                        string host = "";
                        string port = "5432";
                        string password = "";

                        if (!string.IsNullOrEmpty(pid))
                        {
                            var ciResp = await RenderGetAsync($"https://api.render.com/v1/postgres/{Uri.EscapeDataString(pid)}/connection-info", renderApiKey, ct);
                            if (ciResp.Ok)
                            {
                                using var cidoc = JsonDocument.Parse(ciResp.Body);
                                internalUrl = GetStr(cidoc.RootElement, "internalConnectionString");
                                externalUrl = GetStr(cidoc.RootElement, "externalConnectionString");
                                psqlCmd = GetStr(cidoc.RootElement, "psqlCommand");

                                var parseSource = !string.IsNullOrEmpty(externalUrl) ? externalUrl : internalUrl;
                                if (Uri.TryCreate(parseSource, UriKind.Absolute, out var u))
                                {
                                    host = u.Host;
                                    port = u.Port > 0 ? u.Port.ToString() : "5432";
                                    if (string.IsNullOrEmpty(dbName)) dbName = u.AbsolutePath.TrimStart('/');
                                    var ui = u.UserInfo.Split(':');
                                    if (ui.Length > 0 && string.IsNullOrEmpty(dbUser)) dbUser = Uri.UnescapeDataString(ui[0]);
                                    if (ui.Length > 1) password = Uri.UnescapeDataString(ui[1]);
                                }
                            }
                        }

                        databases.Add(new
                        {
                            id = pid,
                            name = pname,
                            region,
                            plan,
                            version,
                            status,
                            expiresAt,
                            databaseName = dbName,
                            databaseUser = dbUser,
                            host,
                            port,
                            password,
                            internalConnectionString = internalUrl,
                            externalConnectionString = externalUrl,
                            psqlCommand = psqlCmd
                        });
                    }
                }
            }

            sw.Stop();
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync(ct);
                // Log ONLY counts (NEVER secret values or API keys)
                await AddLogAsync(conn, targetId, label, "RenderInspect", "Success", 200, sw.ElapsedMilliseconds,
                    $"Inspected {services.Count} service(s), {databases.Count} Postgres DB(s), {totalEnvCount} env var(s).", ct);
            }

            return Results.Ok(new
            {
                success = true,
                label,
                durationMs = sw.ElapsedMilliseconds,
                serviceCount = services.Count,
                databaseCount = databases.Count,
                envVarCount = totalEnvCount,
                services,
                databases
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            return Results.Json(new { success = false, error = ex.Message }, statusCode: 502);
        }
    }

    private static async Task<(bool Ok, int StatusCode, string Body, string Error)> RenderGetAsync(string url, string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await _http.SendAsync(req, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, body, "");
        string err = body.Length > 240 ? body[..240] : body;
        return (false, (int)resp.StatusCode, "", err);
    }

    private static string GetStr(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            _ => ""
        };
    }

    private sealed record TargetRaw(
        long Id, string Name, string Provider, string TargetApiUrl, string TargetLicenseUrl,
        string GitRepo, string GitBranch, string HealthCheckPath, string? RenderServiceId,
        string? TargetDbHost, string EncryptedHook, string EncryptedRenderKey);

    private static async Task<TargetRaw?> GetTargetRawAsync(string connStr, long id, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = new SqliteCommand("""
            SELECT Id, Name, Provider, TargetApiUrl, TargetLicenseUrl, GitRepo, GitBranch,
                   HealthCheckPath, RenderServiceId, TargetDbHost, EncryptedDeployHookUrl, EncryptedRenderApiKey
            FROM DeploymentTargets WHERE Id=@id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new TargetRaw(
            r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetString(5), r.GetString(6), r.GetString(7),
            r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.IsDBNull(10) ? "" : r.GetString(10),
            r.IsDBNull(11) ? "" : r.GetString(11));
    }

    private sealed record HealthProbeResult(string label, string url, bool ok, int? httpStatus, long durationMs, string preview);

    private static async Task<HealthProbeResult> RunHealthProbeAsync(string label, string url, CancellationToken ct)
    {
        var check = await ValidatePublicHttpsUrlAsync(url);
        if (!check.Ok) return new HealthProbeResult(label, url, false, null, 0, check.Error ?? "Blocked URL");

        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            sw.Stop();
            var body = await resp.Content.ReadAsStringAsync(ct);
            var preview = body.Length > 200 ? body[..200] : body;
            return new HealthProbeResult(label, url, resp.IsSuccessStatusCode, (int)resp.StatusCode, sw.ElapsedMilliseconds, preview);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new HealthProbeResult(label, url, false, null, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<(bool Ok, int StatusCode, string? Error, string? Password)> AuthorizeDeveloperAsync(HttpContext ctx, CancellationToken ct)
    {
        string provided = ctx.Request.Headers["X-Developer-Password"].ToString();
        if (string.IsNullOrWhiteSpace(provided))
            return (false, 401, "Developer password required (X-Developer-Password header).", null);

        // Option 1: Local DEVELOPER_MASTER_PASSWORD env var if configured on pos-license-server
        var localExpected = Environment.GetEnvironmentVariable("DEVELOPER_MASTER_PASSWORD");
        if (!string.IsNullOrWhiteSpace(localExpected))
        {
            bool match = CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
                SHA256.HashData(Encoding.UTF8.GetBytes(localExpected.Trim())));
            return match
                ? (true, 200, null, provided)
                : (false, 401, "Invalid developer password.", null);
        }

        // Option 2: Verify against central api.abhishekmahant.in (uses existing Render DEVELOPER_MASTER_PASSWORD)
        var authBase = Environment.GetEnvironmentVariable("KORBIAN_AUTH_API_URL");
        if (string.IsNullOrWhiteSpace(authBase)) authBase = "https://api.abhishekmahant.in";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{authBase.TrimEnd('/')}/api/master-recovery/audit?limit=1");
            req.Headers.Add("X-Developer-Password", provided);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
                return (true, 200, null, provided);
            if ((int)resp.StatusCode == 401)
                return (false, 401, "Invalid developer password.", null);
            return (false, (int)resp.StatusCode, $"Auth check returned HTTP {(int)resp.StatusCode}.", null);
        }
        catch (Exception ex)
        {
            return (false, 503, $"Unable to verify developer password against central API: {ex.Message}", null);
        }
    }

    private static async Task<(bool Ok, string? Error)> ValidatePublicHttpsUrlAsync(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return (false, "Invalid URL format.");
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            return (false, "Only https:// URLs are allowed.");
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return (false, "localhost URLs are blocked.");
        try
        {
            var ips = await Dns.GetHostAddressesAsync(uri.Host);
            foreach (var ip in ips)
            {
                if (IPAddress.IsLoopback(ip) || IsPrivateOrLinkLocal(ip))
                    return (false, $"Private/loopback IP ({ip}) is blocked.");
            }
        }
        catch
        {
            // Keep allowing save if DNS hasn't propagated yet; health/trigger will report error if unreachable
        }
        return (true, null);
    }

    private static bool IsPrivateOrLinkLocal(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Loopback);
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || b[0] == 127
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    private static byte[] DeriveKey(string password)
    {
        var explicitKey = Environment.GetEnvironmentVariable("DEPLOY_SETTINGS_KEY");
        var source = !string.IsNullOrWhiteSpace(explicitKey) ? explicitKey.Trim() : password;
        return SHA256.HashData(Encoding.UTF8.GetBytes(source + "|KORBIAN_DEPLOY_CICD_V1"));
    }

    private static string Encrypt(string plaintext, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        var packed = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, packed, 0, 12);
        Buffer.BlockCopy(tag, 0, packed, 12, 16);
        Buffer.BlockCopy(cipher, 0, packed, 28, cipher.Length);
        return Convert.ToBase64String(packed);
    }

    private static string SafeDecrypt(string encoded, byte[] key)
    {
        if (string.IsNullOrEmpty(encoded)) return "";
        try
        {
            var packed = Convert.FromBase64String(encoded);
            if (packed.Length < 28) return "";
            var plain = new byte[packed.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(28), packed.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return "[DecryptError]";
        }
    }

    private static async Task AddLogAsync(SqliteConnection conn, long? targetId, string targetName, string action, string status, int? httpStatus, long ms, string message, CancellationToken ct)
    {
        await using var cmd = new SqliteCommand("""
            INSERT INTO DeploymentLogs (TargetId, TargetName, Action, Status, HttpStatus, DurationMs, Message, CreatedAtUtc)
            VALUES (@tid, @tname, @act, @st, @http, @ms, @msg, @now);
            """, conn);
        cmd.Parameters.AddWithValue("@tid", (object?)targetId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tname", targetName);
        cmd.Parameters.AddWithValue("@act", action);
        cmd.Parameters.AddWithValue("@st", status);
        cmd.Parameters.AddWithValue("@http", (object?)httpStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ms", ms);
        cmd.Parameters.AddWithValue("@msg", message);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
