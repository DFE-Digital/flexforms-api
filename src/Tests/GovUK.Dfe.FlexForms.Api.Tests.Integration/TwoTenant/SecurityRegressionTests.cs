using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Enums;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Request;
using GovUK.Dfe.CoreLibs.Contracts.ExternalApplications.Models.Response;
using GovUK.Dfe.FlexForms.Domain.Common;
using GovUK.Dfe.FlexForms.Tests.Common.TwoTenant;

namespace GovUK.Dfe.FlexForms.Api.Tests.Integration.TwoTenant;

/// <summary>
/// End-to-end HTTP regressions covering tenant permission scoping, role assignment,
/// contributor revocation, application lifecycle immutability, deleted visibility,
/// and cross-tenant file validation.
/// </summary>
public sealed class SecurityRegressionTests(TwoTenantApi api) : IClassFixture<TwoTenantApi>
{
    private static readonly TestTenant A = TestTenant.A;
    private static readonly TestTenant B = TestTenant.B;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly string SchemaBase64 = Convert.ToBase64String(
        Encoding.UTF8.GetBytes("""{"type":"object","properties":{"name":{"type":"string"}}}"""));

    // Bug 1: Tenant-wide "Any" permissions granted in Tenant B must not apply in Tenant A.
    [Fact]
    public async Task Bug1_TenantWideAnyPermissionsInTenantB_DoNotApplyInTenantA()
    {
        var email = $"any-scope-{Guid.NewGuid():N}@example.com";

        var adminAToken = await api.SignInAsync(A, A.AdminEmail);
        var adminBToken = await api.SignInAsync(B, B.AdminEmail);

        // Add user to both tenants as plain User.
        var createdInA = await AssignRoleAsync(A, adminAToken, email, "Any Scope User", RoleNames.User, [A.TemplateId]);
        await AssignRoleAsync(B, adminBToken, email, "Any Scope User", RoleNames.User, [B.TemplateId]);

        // Grant Application:Any:Read in Tenant B via SetUserPermissions.
        using (var setPerms = await api.Client(B, adminBToken).PutAsJsonAsync(
                   $"v1/users/{createdInA.UserId}/permissions",
                   new
                   {
                       Permissions = new[]
                       {
                           new { ResourceType = "Application", ResourceKey = "Any", AccessType = "Read" },
                           new { ResourceType = "Template", ResourceKey = "Any", AccessType = "Write" },
                       }
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, setPerms.StatusCode);
        }

        // In Tenant B, the user CAN list all applications on B's template.
        var userBToken = await api.SignInAsync(B, email);
        using (var inB = await api.Client(B, userBToken).GetAsync($"v1/applications/templates/{B.TemplateId}?pageSize=13"))
        {
            Assert.Equal(HttpStatusCode.OK, inB.StatusCode);
        }

        // In Tenant A, Tenant B's "Any" grants MUST NOT apply.
        var userAToken = await api.SignInAsync(A, email);
        using (var inA = await api.Client(A, userAToken).GetAsync($"v1/applications/templates/{A.TemplateId}?pageSize=13"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, inA.StatusCode);
        }
    }

    // Bug 2: Any applicant must NOT be able to list another user's applications by email.
    [Fact]
    public async Task Bug2_ApplicantCannotListAnotherUsersApplicationsByEmail()
    {
        var memberToken = await api.SignInAsync(A, A.MemberEmail);

        using var other = await api.Client(A, memberToken)
            .GetAsync($"v1/Users/{Uri.EscapeDataString(A.OwnerEmail)}/applications");
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);

        // Positive control: applicant CAN list their own applications.
        using var own = await api.Client(A, memberToken)
            .GetAsync($"v1/Users/{Uri.EscapeDataString(A.MemberEmail)}/applications");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    // Bug 3: Exact repro — Admin in Tenant B with custom role (Read+Manage on unrelated form X) in Tenant A
    // must get 403 when listing all applications for Tenant A's form T.
    [Fact]
    public async Task Bug3_AdminRoleInTenantB_DoesNotGrantAdminAccessInTenantA()
    {
        var email = $"cross-admin-{Guid.NewGuid():N}@example.com";
        var superAdminAToken = await api.SignInAsync(A, TwoTenantSeeder.SuperAdminEmail);
        var superAdminBToken = await api.SignInAsync(B, TwoTenantSeeder.SuperAdminEmail);
        var adminAToken = await api.SignInAsync(A, A.AdminEmail);

        // Create an unrelated form X in Tenant A.
        var formXId = await CreateTemplateAsync(A, adminAToken, $"Unrelated Form X {Guid.NewGuid():N}");

        // Create a custom role in Tenant A with Read + Manage on form X only.
        var customRoleName = $"FormXManager-{Guid.NewGuid():N}";
        using var roleResp = await api.Client(A, adminAToken).PostAsJsonAsync("v1/roles", new { Name = customRoleName });
        roleResp.EnsureSuccessStatusCode();
        var roleId = (await roleResp.Content.ReadFromJsonAsync<RoleIdDto>())!.RoleId;

        using var permsResp = await api.Client(A, adminAToken).PutAsJsonAsync(
            $"v1/roles/{roleId}/permissions",
            new
            {
                Permissions = new[]
                {
                    new { ResourceType = "Template", ResourceKey = formXId.ToString(), AccessType = "Read" },
                    new { ResourceType = "Template", ResourceKey = formXId.ToString(), AccessType = "Manage" },
                }
            });
        permsResp.EnsureSuccessStatusCode();

        // Assign user the custom role in Tenant A, AND make user an Admin in Tenant B (via SuperAdmin).
        await AssignRoleAsync(A, superAdminAToken, email, "Cross Tenant User", customRoleName, []);
        await AssignRoleAsync(B, superAdminBToken, email, "Cross Tenant User", RoleNames.Admin, []);

        // Sign in to Tenant A as U and try to list all applications on Tenant A's template T.
        var userAToken = await api.SignInAsync(A, email);
        using var listResp = await api.Client(A, userAToken)
            .GetAsync($"v1/applications/templates/{A.TemplateId}?pageSize=17");

        Assert.Equal(HttpStatusCode.Forbidden, listResp.StatusCode);
    }

    // Bug 4: User Manager must be able to fetch the tenant template catalogue for Add/Edit user screens.
    [Fact]
    public async Task Bug4_UserManagerCanListAllTenantTemplates()
    {
        var userManagerToken = await api.SignInAsync(A, A.UserManagerEmail);

        using var resp = await api.Client(A, userManagerToken).GetAsync("v1/templates");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var templates = await resp.Content.ReadFromJsonAsync<List<TemplateDto>>();
        Assert.NotNull(templates);
        Assert.Contains(templates, t => t.TemplateId == A.TemplateId);
    }

    // Bug 5: Removing a non-member from Tenant A must return 404 and leave their Tenant B access intact.
    [Fact]
    public async Task Bug5_RemovingNonMemberReturns404_AndPreservesOtherTenantAccess()
    {
        var email = $"tenant-b-only-{Guid.NewGuid():N}@example.com";
        var adminBToken = await api.SignInAsync(B, B.AdminEmail);
        var adminAToken = await api.SignInAsync(A, A.AdminEmail);

        var userInB = await AssignRoleAsync(B, adminBToken, email, "Tenant B Only", RoleNames.User, [B.TemplateId]);

        using var removeResp = await api.Client(A, adminAToken).DeleteAsync($"v1/users/{userInB.UserId}/tenant");
        Assert.Equal(HttpStatusCode.NotFound, removeResp.StatusCode);

        // User can still sign in to Tenant B and access their template.
        var userBToken = await api.SignInAsync(B, email);
        using var templatesResp = await api.Client(B, userBToken).GetAsync("v1/templates");
        Assert.Equal(HttpStatusCode.OK, templatesResp.StatusCode);
    }

    // Bug 6: Exact repro — removed contributor loses ALL file access (download/upload/delete),
    // and lead applicant (owner) cannot be removed even by an Admin.
    [Fact]
    public async Task Bug6_RemovedContributorLosesFileAccess_AndOwnerCannotBeRemoved()
    {
        var adminAToken = await api.SignInAsync(A, A.AdminEmail);
        var leadEmail = $"lead-{Guid.NewGuid():N}@example.com";
        var contribEmail = $"contrib-{Guid.NewGuid():N}@example.com";

        var lead = await AssignRoleAsync(A, adminAToken, leadEmail, "Lead Applicant", RoleNames.User, [A.TemplateId]);
        var contrib = await AssignRoleAsync(A, adminAToken, contribEmail, "Contributor", RoleNames.User, [A.TemplateId]);

        var leadToken = await api.SignInAsync(A, leadEmail);

        // Lead creates application X.
        var app = await CreateApplicationAsync(A, leadToken, A.TemplateId);

        // Lead invites contributor C.
        using (var addContrib = await api.Client(A, leadToken).PostAsJsonAsync(
                   $"v1/applications/{app.ApplicationId}/contributors",
                   new { Name = "Contributor", Email = contribEmail }))
        {
            Assert.Equal(HttpStatusCode.OK, addContrib.StatusCode);
        }

        // C signs in and uploads a file.
        var contribTokenBefore = await api.SignInAsync(A, contribEmail);
        var fileId = await UploadFileAsync(A, contribTokenBefore, app.ApplicationId, "contrib-file.pdf");

        // Lead removes C.
        using (var removeContrib = await api.Client(A, leadToken)
                   .DeleteAsync($"v1/applications/{app.ApplicationId}/contributors/{contrib.UserId}"))
        {
            Assert.Equal(HttpStatusCode.OK, removeContrib.StatusCode);
        }

        // C signs in fresh (new token reflecting updated permissions) and tries download, upload, delete.
        var contribTokenAfter = await api.SignInAsync(A, contribEmail);
        using (var download = await api.Client(A, contribTokenAfter)
                   .GetAsync($"v1/applications/{app.ApplicationId}/files/{fileId}/download"))
        {
            Assert.True(download.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
                $"Expected 403/404 for download, got {download.StatusCode}");
        }

        using (var upload = await api.Client(A, contribTokenAfter)
                   .PostAsync($"v1/applications/{app.ApplicationId}/files", MultipartPdf("after-removal.pdf")))
        {
            Assert.True(upload.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
                $"Expected 403/404 for upload, got {upload.StatusCode}");
        }

        using (var delete = await api.Client(A, contribTokenAfter)
                   .DeleteAsync($"v1/applications/{app.ApplicationId}/files/{fileId}"))
        {
            Assert.True(delete.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
                $"Expected 403/404 for delete, got {delete.StatusCode}");
        }

        // Admin tries to remove the lead applicant (owner) -> refused (400 or 409).
        using (var removeLead = await api.Client(A, adminAToken)
                   .DeleteAsync($"v1/applications/{app.ApplicationId}/contributors/{lead.UserId}"))
        {
            Assert.True(removeLead.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
                $"Expected 400/409 when removing owner, got {removeLead.StatusCode}");
        }
    }

    // Bug 7: Tenant A's FileValidation key must NOT be able to record a validation result on Tenant B's file.
    [Fact]
    public async Task Bug7_FileValidationResultCannotBeRecordedCrossTenant()
    {
        using var client = api.Client(A, apiKey: A.FileValidationApiKey);
        using var resp = await client.PostAsJsonAsync(
            $"v1/integrations/files/{B.FileId}/validation-result",
            new { IsValid = true, Message = "Cross-tenant attempt", Source = "test" });

        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.NotFound, $"Expected 404, got {(int)resp.StatusCode}: {body}");
    }

    // Bug 8 & Bug 9: Submitted and Deleted applications cannot be changed by applicants,
    // and Deleted applications are hidden from non-admins.
    [Fact]
    public async Task Bug8And9_SubmittedAndDeletedApplications_AreImmutableForApplicantsAndDeletedAreHidden()
    {
        var adminAToken = await api.SignInAsync(A, A.AdminEmail);
        var applicantEmail = $"lifecycle-{Guid.NewGuid():N}@example.com";
        await AssignRoleAsync(A, adminAToken, applicantEmail, "Lifecycle User", RoleNames.User, [A.TemplateId]);
        var applicantToken = await api.SignInAsync(A, applicantEmail);

        // Create two applications: one to submit, one to delete.
        var toSubmit = await CreateApplicationAsync(A, applicantToken, A.TemplateId);
        var toDelete = await CreateApplicationAsync(A, applicantToken, A.TemplateId);

        // Refresh applicant token so it has the newly granted per-application permissions.
        applicantToken = await api.SignInAsync(A, applicantEmail);
        var submittedFileId = await UploadFileAsync(A, applicantToken, toSubmit.ApplicationId, "submitted.pdf");
        var deletedFileId = await UploadFileAsync(A, applicantToken, toDelete.ApplicationId, "deleted.pdf");

        // Submit the first application.
        using (var submitResp = await api.Client(A, applicantToken)
                   .PostAsync($"v1/applications/{toSubmit.ApplicationId}/submit", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, submitResp.StatusCode);
        }

        // Bug 8 (Submitted): Applicant cannot append response, upload file, delete file, or add contributor.
        var bodyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"name":"tampered"}"""));
        using (var respSave = await api.Client(A, applicantToken).PostAsJsonAsync(
                   $"v1/applications/{toSubmit.ApplicationId}/responses",
                   new { ResponseBody = bodyBase64 }))
        {
            Assert.Equal(HttpStatusCode.Conflict, respSave.StatusCode);
        }

        using (var respUpload = await api.Client(A, applicantToken)
                   .PostAsync($"v1/applications/{toSubmit.ApplicationId}/files", MultipartPdf("tampered.pdf")))
        {
            Assert.Equal(HttpStatusCode.Conflict, respUpload.StatusCode);
        }

        using (var respDeleteFile = await api.Client(A, applicantToken)
                   .DeleteAsync($"v1/applications/{toSubmit.ApplicationId}/files/{submittedFileId}"))
        {
            Assert.Equal(HttpStatusCode.Conflict, respDeleteFile.StatusCode);
        }

        using (var respAddContrib = await api.Client(A, applicantToken).PostAsJsonAsync(
                   $"v1/applications/{toSubmit.ApplicationId}/contributors",
                   new { Name = "Late Contrib", Email = $"late-{Guid.NewGuid():N}@example.com" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, respAddContrib.StatusCode);
        }

        // Delete the second application as Admin.
        using (var deleteApp = await api.Client(A, adminAToken)
                   .DeleteAsync($"v1/applications/{toDelete.ApplicationId}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleteApp.StatusCode);
        }

        // Bug 8 (Deleted): Applicant cannot modify or submit the deleted application.
        using (var delSave = await api.Client(A, applicantToken).PostAsJsonAsync(
                   $"v1/applications/{toDelete.ApplicationId}/responses",
                   new { ResponseBody = bodyBase64 }))
        {
            Assert.Equal(HttpStatusCode.NotFound, delSave.StatusCode);
        }

        using (var delSubmit = await api.Client(A, applicantToken)
                   .PostAsync($"v1/applications/{toDelete.ApplicationId}/submit", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, delSubmit.StatusCode);
        }

        using (var delUpload = await api.Client(A, applicantToken)
                   .PostAsync($"v1/applications/{toDelete.ApplicationId}/files", MultipartPdf("after-delete.pdf")))
        {
            Assert.Equal(HttpStatusCode.NotFound, delUpload.StatusCode);
        }

        using (var delDeleteFile = await api.Client(A, applicantToken)
                   .DeleteAsync($"v1/applications/{toDelete.ApplicationId}/files/{deletedFileId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, delDeleteFile.StatusCode);
        }

        // Bug 9: Deleted application is hidden from non-admins on listings and single-app sub-endpoints.
        using (var myList = await api.Client(A, applicantToken)
                   .GetAsync($"v1/Users/{Uri.EscapeDataString(applicantEmail)}/applications"))
        {
            Assert.Equal(HttpStatusCode.OK, myList.StatusCode);
            var json = await myList.Content.ReadAsStringAsync();
            Assert.DoesNotContain(toDelete.ApplicationReference, json);
            Assert.Contains(toSubmit.ApplicationReference, json);
        }

        using (var filesRead = await api.Client(A, applicantToken)
                   .GetAsync($"v1/applications/{toDelete.ApplicationId}/files"))
        {
            Assert.Equal(HttpStatusCode.NotFound, filesRead.StatusCode);
        }

        using (var fileDownload = await api.Client(A, applicantToken)
                   .GetAsync($"v1/applications/{toDelete.ApplicationId}/files/{deletedFileId}/download"))
        {
            Assert.Equal(HttpStatusCode.NotFound, fileDownload.StatusCode);
        }

        using (var contribsRead = await api.Client(A, applicantToken)
                   .GetAsync($"v1/applications/{toDelete.ApplicationId}/contributors"))
        {
            Assert.Equal(HttpStatusCode.NotFound, contribsRead.StatusCode);
        }

        using (var previewRead = await api.Client(A, applicantToken)
                   .GetAsync($"v1/applications/reference/{toDelete.ApplicationReference}/preview/download"))
        {
            Assert.Equal(HttpStatusCode.NotFound, previewRead.StatusCode);
        }

        // Positive control: Admin CAN still see the deleted application in template listings.
        using (var adminList = await api.Client(A, adminAToken)
                   .GetAsync($"v1/applications/templates/{A.TemplateId}?status=Deleted&pageSize=23"))
        {
            Assert.Equal(HttpStatusCode.OK, adminList.StatusCode);
            var json = await adminList.Content.ReadAsStringAsync();
            Assert.Contains(toDelete.ApplicationReference, json);
        }
    }

    // Bug 10: Tenant Admins must NOT be able to assign the Admin role; only platform SuperAdmins can.
    [Fact]
    public async Task Bug10_TenantAdminCannotAssignAdminRole_OnlySuperAdminCan()
    {
        var targetEmail = $"promoted-{Guid.NewGuid():N}@example.com";
        var tenantAdminToken = await api.SignInAsync(A, A.AdminEmail);
        var superAdminToken = await api.SignInAsync(A, TwoTenantSeeder.SuperAdminEmail);

        using (var denied = await api.Client(A, tenantAdminToken).PostAsJsonAsync(
                   "v1/users/roles",
                   new { Email = targetEmail, Name = "Promoted User", Role = RoleNames.Admin, TemplateIds = Array.Empty<Guid>() }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        using (var allowed = await api.Client(A, superAdminToken).PostAsJsonAsync(
                   "v1/users/roles",
                   new { Email = targetEmail, Name = "Promoted User", Role = RoleNames.Admin, TemplateIds = Array.Empty<Guid>() }))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    // ---- Helpers ----

    private async Task<UserDto> AssignRoleAsync(
        TestTenant tenant,
        string bearerToken,
        string email,
        string name,
        string role,
        Guid[] templateIds)
    {
        using var resp = await api.Client(tenant, bearerToken).PostAsJsonAsync(
            "v1/users/roles",
            new { Email = email, Name = name, Role = role, TemplateIds = templateIds });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<UserDto>(JsonOptions))!;
    }

    private async Task<Guid> CreateTemplateAsync(TestTenant tenant, string bearerToken, string name)
    {
        using var resp = await api.Client(tenant, bearerToken).PostAsJsonAsync(
            "v1/templates",
            new { Name = name, InitialVersionNumber = "1.0.0", JsonSchema = SchemaBase64 });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<TemplateIdDto>(JsonOptions))!.TemplateId;
    }

    private async Task<ApplicationDto> CreateApplicationAsync(TestTenant tenant, string bearerToken, Guid templateId)
    {
        var initialBody = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"name":"initial"}"""));
        using var resp = await api.Client(tenant, bearerToken).PostAsJsonAsync(
            "v1/applications",
            new { TemplateId = templateId, InitialResponseBody = initialBody });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ApplicationDto>(JsonOptions))!;
    }

    private async Task<Guid> UploadFileAsync(TestTenant tenant, string bearerToken, Guid applicationId, string fileName)
    {
        using var resp = await api.Client(tenant, bearerToken)
            .PostAsync($"v1/applications/{applicationId}/files", MultipartPdf(fileName));
        resp.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static MultipartFormDataContent MultipartPdf(string fileName)
    {
        var content = new MultipartFormDataContent
        {
            { new ByteArrayContent("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"u8.ToArray()), "file", fileName },
            { new StringContent(fileName), "name" },
        };
        return content;
    }

    private sealed record RoleIdDto(Guid RoleId);
    private sealed record TemplateIdDto(Guid TemplateId);
}
