using System;
using System.Collections.Generic;
using System.IO;
using GovUK.Dfe.FlexForms.Application.Applications.QueryObjects;
using GovUK.Dfe.FlexForms.Application.Common.EventHandlers;
using GovUK.Dfe.FlexForms.Application.Messaging;
using GovUK.Dfe.FlexForms.Application.Options;
using GovUK.Dfe.FlexForms.Application.Services;
using GovUK.Dfe.FlexForms.Application.Users.QueryObjects;
using GovUK.Dfe.CoreLibs.FileStorage.Interfaces;
using GovUK.Dfe.CoreLibs.Messaging.MassTransit.Helpers;
using GovUK.Dfe.CoreLibs.Messaging.MassTransit.Interfaces;
using GovUK.Dfe.CoreLibs.Messaging.MassTransit.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using GovUK.Dfe.FlexForms.Domain.Entities;
using GovUK.Dfe.FlexForms.Domain.Interfaces.Repositories;
using GovUK.Dfe.FlexForms.Domain.Tenancy;

namespace GovUK.Dfe.FlexForms.Application.Applications.EventHandlers;

public sealed class FileUploadedDomainEventHandler(
    ILogger<FileUploadedDomainEventHandler> logger,
    IEventPublisher publishEndpoint,
    ITenantContextAccessor tenantContextAccessor,
    ITenantAzureFileStorageFactory tenantAzureFileStorageFactory,
    IEnumerable<IAzureSpecificOperations> azureSpecificOperations,
    IApplicationRepository applicationRepository,
    IEaRepository<User> userRepository,
    IEventTriggerDispatcher eventTriggerDispatcher,
    IHostEnvironment hostEnvironment)
    : BaseEventHandler<Domain.Events.FileUploadedDomainEvent>(logger)
{
    protected override async Task HandleEvent(
        Domain.Events.FileUploadedDomainEvent notification, 
        CancellationToken cancellationToken)
    {
        var file = notification.File;

        var fileName = file.FileName;

        // FileURL is the Azure File Share path: {applicationReference}/{hashedFileName}
        var fileUrl = $"{file.Path}/{fileName}";

        var tenant = tenantContextAccessor.CurrentTenant
            ?? throw new InvalidOperationException("Tenant context is required to publish file upload events.");

        var provider = tenant.Settings.GetValue<string>("FileStorage:Provider");

        // Prefer tenant Azure credentials (TenantConfig) for SAS. Fall back to host DI only when
        // the tenant is not Azure-backed (e.g. Local host Hybrid registration).
        var tenantAzure = tenantAzureFileStorageFactory.GetAzureOperationsOrNull(tenant);
        IAzureSpecificOperations? azureOps = tenantAzure;
        azureOps ??= azureSpecificOperations.FirstOrDefault();

        string sasUri;
        bool isAzureFileShare;
        if (ShouldUseLocalFileUri(provider, azureOps, hostEnvironment))
        {
            sasUri = BuildLocalFileUri(tenant, fileUrl);
            isAzureFileShare = false;
            logger.LogInformation(
                "Disk FileStorage (Provider={Provider}, Environment={Environment}) — using file URI for scan request",
                provider ?? "(unset)",
                hostEnvironment.EnvironmentName);
        }
        else
        {
            sasUri = await azureOps!.GenerateSasTokenAsync(
                fileUrl, DateTimeOffset.UtcNow.AddHours(1), "r", cancellationToken);
            isAzureFileShare = true;
            logger.LogInformation(
                "Generated Azure SAS for scan request from {Source} for {FilePath}",
                tenantAzure is not null ? "tenant FileStorage:Azure" : "host IAzureSpecificOperations",
                fileUrl);
        }

        var templateId = await TryResolveTemplateIdAsync(file.ApplicationId, cancellationToken);
        var userId = file.UploadedBy.Value.ToString();

        // Create the integration event
        var fileUploadedEvent = new GovUK.Dfe.CoreLibs.Messaging.Contracts.Messages.Events.ScanRequestedEvent(
            FileId:file.Id?.Value.ToString(),
            FileHash: notification.FileHash,
            Reference:file.ApplicationId.Value.ToString(),
            FileName: fileName,
            Path:file.Path,
            IsAzureFileShare: isAzureFileShare,
            FileUri: sasUri,
            ServiceName: $"extapi-{tenant.Name}",
            Metadata: new Dictionary<string, object>
            {
                { ScanEventRouting.TenantIdMetadata, tenant.Id.ToString() },
                { ScanEventRouting.TenantNameMetadata, tenant.Name },
                { ScanEventRouting.ApplicationNameMetadata, tenant.Settings["ApplicationName"] ?? tenant.Name },
                { ScanEventRouting.ReferenceMetadata, file.Application!.ApplicationReference },
                { ScanEventRouting.ApplicationIdMetadata, file.ApplicationId.Value },
                { ScanEventRouting.UserIdMetadata, file.UploadedBy.Value },
                { ScanEventRouting.OriginalFileNameMetadata, file.OriginalFileName },
                { ScanEventRouting.InstanceIdentifierMetadata, InstanceIdentifierHelper.GetInstanceIdentifier(tenant.Settings) ?? "" },
                { ScanEventRouting.TemplateIdMetadata, templateId ?? string.Empty },
            }
        );

        // TenantId/TenantName headers are stamped by TenantAwareEventPublisher.
        // Template and user are scan-specific so generic EventTriggers publishing is unchanged.
        var propertiesBuilder = AzureServiceBusMessagePropertiesBuilder
            .Create()
            .AddCustomProperty("serviceName", $"extapi-{tenant.Name}")
            .AddCustomProperty(ScanEventRouting.UserIdHeader, userId);

        if (!string.IsNullOrWhiteSpace(templateId))
            propertiesBuilder.AddCustomProperty(ScanEventRouting.TemplateIdHeader, templateId);

        var messageProperties = propertiesBuilder.Build();

        // Publish to Azure Service Bus via MassTransit. A bus failure must not roll back
        // the upload: the file is already stored, and the HTTP response should still succeed.
        try
        {
            await publishEndpoint.PublishAsync(
                fileUploadedEvent,
                messageProperties,
                cancellationToken);

            logger.LogInformation(
                "Published ScanRequestedEvent to service bus - File: {FileName}",
                file.OriginalFileName);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to publish ScanRequestedEvent to Service Bus for file {FileName} ({FileId}). The file was saved; virus scan was not requested.",
                file.OriginalFileName,
                file.Id?.Value);
        }

        await DispatchConfiguredEventsAsync(notification, sasUri, cancellationToken);
    }

    /// <summary>
    /// Publishes the tenant's FileUploaded event bindings. Runs after the mandatory scan request
    /// so a mapping or configuration problem can never block virus scanning.
    /// </summary>
    private async Task DispatchConfiguredEventsAsync(
        Domain.Events.FileUploadedDomainEvent notification,
        string fileUri,
        CancellationToken cancellationToken)
    {
        var file = notification.File;

        try
        {
            var application = await new GetApplicationByIdQueryObject(file.ApplicationId)
                .Apply(applicationRepository.Query().AsNoTracking())
                .FirstOrDefaultAsync(cancellationToken);

            var templateId = application?.TemplateVersion?.TemplateId.Value.ToString();
            if (string.IsNullOrEmpty(templateId))
            {
                logger.LogWarning(
                    "Could not resolve a template for application {ApplicationId}; skipping FileUploaded event dispatch.",
                    file.ApplicationId.Value);
                return;
            }

            var latestResponse = await applicationRepository.GetLatestResponseAsync(
                file.ApplicationId,
                cancellationToken);

            var formData = ApplicationFormDataParser.Parse(latestResponse?.ResponseBody);

            var uploader = await ResolveUserAsync(
                file.UploadedBy,
                file.UploadedByUser,
                cancellationToken);

            // The lead applicant created the application; the uploader may be an invited
            // contributor, so only re-query when they are different people.
            var leadApplicant = application!.CreatedBy == file.UploadedBy
                ? uploader
                : await ResolveUserAsync(
                    application.CreatedBy,
                    application.CreatedByUser,
                    cancellationToken);

            var platformMetadata = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [PlatformEventMetadataKeys.ApplicationId] = file.ApplicationId.Value.ToString(),
                [PlatformEventMetadataKeys.ApplicationReference] = application.ApplicationReference,
                [PlatformEventMetadataKeys.FileId] = file.Id?.Value.ToString(),
                [PlatformEventMetadataKeys.FileName] = file.FileName,
                [PlatformEventMetadataKeys.OriginalFileName] = file.OriginalFileName,
                [PlatformEventMetadataKeys.FilePath] = file.Path,
                [PlatformEventMetadataKeys.FileUri] = fileUri,
                [PlatformEventMetadataKeys.FileHash] = notification.FileHash,
                [PlatformEventMetadataKeys.FileSize] = file.FileSize,
                [PlatformEventMetadataKeys.UploaderUserId] = file.UploadedBy.Value.ToString(),
                [PlatformEventMetadataKeys.UploaderEmail] = uploader?.Email,
                [PlatformEventMetadataKeys.UploaderName] = uploader?.Name,
                [PlatformEventMetadataKeys.LeadApplicantName] = leadApplicant?.Name,
                [PlatformEventMetadataKeys.UploadedOn] = file.UploadedOn
            };

            await eventTriggerDispatcher.DispatchAsync(
                EventTriggerType.FileUploaded,
                file.ApplicationId.Value,
                application.ApplicationReference,
                templateId,
                formData,
                platformMetadata,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error dispatching FileUploaded events for application {ApplicationId}",
                file.ApplicationId.Value);
        }
    }

    private async Task<string?> TryResolveTemplateIdAsync(
        Domain.ValueObjects.ApplicationId applicationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var application = await applicationRepository.Query()
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken);

            return application?.TemplateVersion?.TemplateId.Value.ToString();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not resolve template for scan request metadata on application {ApplicationId}",
                applicationId.Value);
            return null;
        }
    }

    private async Task<User?> ResolveUserAsync(
        Domain.ValueObjects.UserId userId,
        User? loadedUser,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(loadedUser?.Email))
            return loadedUser;

        try
        {
            return await new GetUserByIdQueryObject(userId)
                .Apply(userRepository.Query().AsNoTracking())
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not resolve user {UserId} for FileUploaded event metadata",
                userId.Value);
            return null;
        }
    }

    /// <summary>
    /// Local provider is always disk-only. Hybrid on Development/Local skips Azure SAS because
    /// TenantConfig often mirrors Container Apps (Hybrid + Azure credentials) while the laptop
    /// has no Azure Files mount — uploads land on <c>Local.BaseDirectory</c> only.
    /// </summary>
    internal static bool ShouldUseLocalFileUri(
        string? provider,
        IAzureSpecificOperations? azureOps,
        IHostEnvironment hostEnvironment)
    {
        if (string.Equals(provider, "Local", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(provider, "Hybrid", StringComparison.OrdinalIgnoreCase)
            && IsDeveloperHost(hostEnvironment))
            return false;

        return azureOps is null;
    }

    private static bool IsDeveloperHost(IHostEnvironment hostEnvironment) =>
        hostEnvironment.IsDevelopment()
        && hostEnvironment.IsEnvironment("Local");

    /// <summary>
    /// Builds a <c>file://</c> URI under the tenant disk base directory (not host cwd/Uploads).
    /// </summary>
    internal static string BuildLocalFileUri(TenantConfiguration tenant, string relativeFilePath)
    {
        var baseDirectory = tenant.Settings.GetValue<string>("FileStorage:Local:BaseDirectory");
        if (string.IsNullOrWhiteSpace(baseDirectory))
            baseDirectory = Path.Combine(Directory.GetCurrentDirectory(), "Uploads");

        var combined = Path.Combine(
            baseDirectory,
            relativeFilePath.Replace('/', Path.DirectorySeparatorChar));
        var fullPath = Path.GetFullPath(combined);
        return new Uri(fullPath).AbsoluteUri;
    }
}
