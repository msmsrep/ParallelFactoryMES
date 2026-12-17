using MesApp.Api.Services;
using MesApp.Core.Contracts.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MesApp.Api.Controllers;

/// <summary>帳票の印字設定（Spec.md 3.8 帳票・ラベル発行基盤。D-10-10-03・D-50-30-06 ほかの帳票に印字するコードの種類）</summary>
[ApiController]
[Route("api/print-settings")]
[Authorize]
public class PrintSettingsController(PrintSettingsService settings) : ControllerBase
{
    [HttpGet]
    public ActionResult<PrintSettingsResponse> Get() => new PrintSettingsResponse(settings.CodeType);
}
