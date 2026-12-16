using Asp.Versioning;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Request;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Application.Users.Commands;
using GovUK.Dfe.FlexForms.Application.Users.Queries;
using GovUK.Dfe.FlexForms.Infrastructure.Security;
using GovUK.Dfe.FlexForms.Application.PlatformHandoff;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using GovUK.Dfe.CoreLibs.Http.Models;
using GovUK.Dfe.FlexForms.Application.Applications.Commands;
using System.Threading;

namespace GovUK.Dfe.FlexForms.Api.Controllers
{
    [ApiController]
    [ApiVersion("1.0")]
    [Route("v{version:apiVersion}/[controller]")]
    public class TokensController(ISender sender) : ControllerBase
    {
        /// <summary>
        /// Exchanges an DSI token for our ExternalApplications InternalUser JWT.
        /// </summary>
        [HttpPost("exchange")]
        [SwaggerResponse(200, "Token exchanged successfully.", typeof(ExchangeTokenDto))]
        [SwaggerResponse(400, "Invalid request data.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid user token", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<ExchangeTokenDto>> Exchange(
            [FromBody] ExchangeTokenRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(
            new ExchangeTokenQuery(request.AccessToken), cancellationToken);

            return new ObjectResult(result)
            {
                StatusCode = StatusCodes.Status200OK
            };
        }

        /// <summary>
        /// Redeems a platform handoff code (issued from the Ledger) in the current tenant. Body: <c>code</c> and
        /// <c>hostname</c> (the host the code was opened on). The code is consumed. Returns <c>email</c>,
        /// <c>name</c>, <c>assertion</c> (the session's subject token for <c>exchange</c>) and <c>expiresAtUtc</c>.
        /// </summary>
        [HttpPost("platform-handoff/redeem")]
        [SwaggerResponse(200, "The SuperAdmin's handoff session.", typeof(Dictionary<string, string>))]
        [SwaggerResponse(400, "The code is invalid, expired, used or for another host.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Not a platform SuperAdmin in this tenant, or handoff is switched off.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<Dictionary<string, string>>> RedeemPlatformHandoff(
            [FromBody] Dictionary<string, string> request,
            CancellationToken cancellationToken)
        {
            request ??= new Dictionary<string, string>();
            request.TryGetValue(PlatformHandoffContract.CodeField, out var code);
            request.TryGetValue(PlatformHandoffContract.HostnameField, out var hostname);

            var result = await sender.Send(new RedeemPlatformHandoffCommand(code, hostname), cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Ok(result.Value);
        }

        /// <summary>
        /// Generates a 6 digit Test Authentication one-time password and emails it to the user.
        /// The password is valid for one hour. Returns 423 without emailing anything when an administrator has locked
        /// the email out.
        /// </summary>
        [HttpPost("test-auth-password")]
        [SwaggerResponse(202, "One-time password emailed to the user.")]
        [SwaggerResponse(400, "Invalid request data.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Test Authentication is not enabled for this tenant.", typeof(ExceptionResponse))]
        [SwaggerResponse(423, "An administrator has locked this email out of Test Authentication sign-in.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<IActionResult> SendTestAuthPassword(
            [FromBody] SendTestAuthPasswordRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(new SendTestAuthPasswordCommand(request.Email), cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Accepted();
        }

        /// <summary>
        /// Verifies a Test Authentication one-time password. A valid password is consumed.
        /// </summary>
        [HttpPost("test-auth-password/verify")]
        [SwaggerResponse(200, "Verification outcome.", typeof(VerifyTestAuthPasswordResponse))]
        [SwaggerResponse(400, "Invalid request data.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Test Authentication is not enabled for this tenant.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<VerifyTestAuthPasswordResponse>> VerifyTestAuthPassword(
            [FromBody] VerifyTestAuthPasswordRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(
                new VerifyTestAuthPasswordCommand(request.Email, request.Password),
                cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Ok(result.Value);
        }

        /// <summary>
        /// Verifies a code from the authenticator app the user enrolled for Test Authentication in this tenant.
        /// An alternative to the emailed one-time password; each code is accepted once.
        /// </summary>
        [HttpPost("test-auth-authenticator/verify")]
        [SwaggerResponse(200, "Verification outcome.", typeof(VerifyTestAuthPasswordResponse))]
        [SwaggerResponse(400, "Invalid request data.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Test Authentication is not enabled for this tenant.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<VerifyTestAuthPasswordResponse>> VerifyTestAuthAuthenticatorCode(
            [FromBody] VerifyTestAuthAuthenticatorCodeRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(
                new VerifyTestAuthAuthenticatorCodeCommand(request.Email, request.Code),
                cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Ok(result.Value);
        }

        /// <summary>
        /// Uses an administrator-issued setup code to start Test Authentication authenticator app enrolment for the
        /// email it was issued for. The code is consumed. Complete enrolment with
        /// <c>test-auth-authenticator/invite/confirm</c>.
        /// </summary>
        [HttpPost("test-auth-authenticator/invite/redeem")]
        [SwaggerResponse(200, "Pending enrolment.", typeof(BeginTestAuthAuthenticatorSetupResponse))]
        [SwaggerResponse(400, "Invalid request data, or the setup code is incorrect, expired or used.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Test Authentication is not enabled for this tenant.", typeof(ExceptionResponse))]
        [SwaggerResponse(423, "An administrator has locked this email out of Test Authentication sign-in.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<BeginTestAuthAuthenticatorSetupResponse>> RedeemTestAuthAuthenticatorInvite(
            [FromBody] RedeemTestAuthAuthenticatorInviteRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(
                new RedeemTestAuthAuthenticatorInviteCommand(request.Email, request.InviteCode),
                cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Ok(result.Value);
        }

        /// <summary>
        /// Completes an enrolment started from a setup code with a code from the new authenticator app.
        /// <c>isValid</c> is true when the app is now enrolled.
        /// </summary>
        [HttpPost("test-auth-authenticator/invite/confirm")]
        [SwaggerResponse(200, "Whether the authenticator app is now enrolled.", typeof(VerifyTestAuthPasswordResponse))]
        [SwaggerResponse(400, "Invalid request data.", typeof(ExceptionResponse))]
        [SwaggerResponse(401, "Unauthorized - no valid service token", typeof(ExceptionResponse))]
        [SwaggerResponse(403, "Test Authentication is not enabled for this tenant.", typeof(ExceptionResponse))]
        [SwaggerResponse(500, "Internal server error.", typeof(ExceptionResponse))]
        [Authorize(Policy = "ServiceCallers")]
        public async Task<ActionResult<VerifyTestAuthPasswordResponse>> ConfirmTestAuthAuthenticatorInviteSetup(
            [FromBody] VerifyTestAuthAuthenticatorCodeRequest request,
            CancellationToken cancellationToken)
        {
            var result = await sender.Send(
                new ConfirmTestAuthAuthenticatorInviteSetupCommand(request.Email, request.Code),
                cancellationToken);

            if (!result.IsSuccess)
                return ToErrorResult(result.ErrorCode, result.Error);

            return Ok(result.Value);
        }

        private ObjectResult ToErrorResult(DomainErrorCode? errorCode, string? error)
        {
            if (errorCode == DomainErrorCode.Forbidden)
                return StatusCode(StatusCodes.Status403Forbidden, new ExceptionResponse { Message = error });

            // Test Authentication handlers only return Conflict when an administrator has locked the email out.
            if (errorCode == DomainErrorCode.Conflict)
                return StatusCode(StatusCodes.Status423Locked, new ExceptionResponse { Message = error });

            return BadRequest(new ExceptionResponse { Message = error });
        }
    }
}
