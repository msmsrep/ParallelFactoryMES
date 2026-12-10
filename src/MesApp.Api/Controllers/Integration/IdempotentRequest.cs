using System.Security.Claims;
using System.Text.Json;
using MesApp.Api.Localization;
using MesApp.Api.Services;
using MesApp.Core.Constants;
using Microsoft.AspNetCore.Mvc;

namespace MesApp.Api.Controllers.Integration;

/// <summary>
/// 連携API の書き込みを <c>Idempotency-Key</c> の下で行う共通の処理（CSV取込・差立・生産計画の置換）。
/// キーが無い・検証のみ（dryRun）なら、そのまま行う。応答はエラー（422）も含めて残す——
/// 同じ要求を送り直しても同じ結果になるため
/// </summary>
internal static class IdempotentRequest
{
    public static async Task<IActionResult> RunAsync(
        ControllerBase controller, IdempotencyService idempotency, JsonSerializerOptions json,
        byte[] body, bool dryRun, Func<Task<(int Status, object Body)>> run)
    {
        var request = controller.Request;
        var key = request.Headers[IdempotencyService.HeaderName].ToString().Trim();
        if (dryRun || key.Length == 0)
        {
            var (status, result) = await run();
            return controller.StatusCode(status, result);
        }
        if (key.Length > IdempotencyService.MaxKeyLength)
        {
            return controller.BadRequestProblem(ApiText.T("Idempotency-Key は{0}文字以内にしてください。", IdempotencyService.MaxKeyLength));
        }

        var user = controller.User;
        var caller = user.FindFirstValue(MesClaimTypes.ApiKeyId) is { } keyId
            ? $"key:{keyId}"
            : $"user:{user.FindFirstValue(ClaimTypes.NameIdentifier)}";
        switch (await idempotency.StartAsync(caller, key, IdempotencyService.HashRequest(request, body), controller.HttpContext.RequestAborted))
        {
            case IdempotencyStart.Replay replay:
                controller.Response.Headers["Idempotent-Replayed"] = "true";
                return new ContentResult { StatusCode = replay.StatusCode, Content = replay.Body, ContentType = "application/json; charset=utf-8" };
            case IdempotencyStart.Conflict { InProgress: true }:
                return controller.ConflictProblem(ApiText.T("同じ Idempotency-Key の要求を処理しています。終わってから送り直してください。"));
            case IdempotencyStart.Conflict:
                return controller.ConflictProblem(ApiText.T("この Idempotency-Key は、内容の違う要求で既に使われています。新しい要求には新しいキーを付けてください。"));
            case IdempotencyStart.Proceed proceed:
                try
                {
                    var (status, result) = await run();
                    await idempotency.CompleteAsync(proceed.Id, status,
                        JsonSerializer.Serialize(result, result.GetType(), json), CancellationToken.None);
                    return controller.StatusCode(status, result);
                }
                catch
                {
                    await idempotency.AbandonAsync(proceed.Id);
                    throw;
                }
            default:
                throw new InvalidOperationException();
        }
    }
}
