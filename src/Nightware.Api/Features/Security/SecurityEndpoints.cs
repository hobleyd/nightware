using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

using Nightware.Api.Features.Security.Dto;
using Nightware.Api.Graph;
using Nightware.Application.Common.Identity;
using Nightware.Application.Security;
using Nightware.Domain.Kernel;

namespace Nightware.Api.Features.Security;

public static partial class SecurityEndpoints
{
    /// <summary>
    /// <c>POST security/threatSubmission/emailThreats</c> (ADR 0010 D6, amending ADR 0001 §43): the message named by
    /// <c>messageUrl</c> is resolved like a <c>/users/{id}</c> route and reported through <see cref="ReportThreat"/>.
    /// </summary>
    public static RouteGroupBuilder MapSecurityEndpoints(this RouteGroupBuilder graph)
    {
        graph.MapPost("/security/threatSubmission/emailThreats", SubmitEmailThreatAsync);
        return graph;
    }

    private static async Task<IResult> SubmitEmailThreatAsync(
        [FromBody] EmailThreatSubmissionRequestDto? body, IMailboxResolver mailboxes, ReportThreat useCase, IUserContext caller, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return GraphResults.Error(Error.Validation("A threat submission needs a body.", "body"));
        }

        if (body.ODataType is not null && !string.Equals(body.ODataType, EmailThreatSubmissionDto.UrlSubmissionType, StringComparison.Ordinal))
        {
            return GraphResults.Error(Error.Validation(
                $"Only {EmailThreatSubmissionDto.UrlSubmissionType} is supported: name the message by its messageUrl.", "@odata.type"));
        }

        if (!ThreatCategories.TryParse(body.Category, out var category))
        {
            return GraphResults.Error(Error.Validation("category must be one of notJunk, spam, phishing or malware.", "category"));
        }

        var message = ThreatMessageUrl.Parse(body.MessageUrl);
        if (!message.IsSuccess)
        {
            return GraphResults.Error(message.Error);
        }

        var mailbox = await mailboxes.ResolveAsync(message.Value.UserSegment, cancellationToken);
        if (!mailbox.IsSuccess)
        {
            return GraphResults.Error(mailbox.Error);
        }

        var reported = await useCase.ExecuteAsync(mailbox.Value, message.Value.MessageId, category, cancellationToken);
        var audit = loggers.CreateLogger("Nightware.Audit.ThreatReports");
        var categoryName = ThreatCategories.ToGraph(category);
        if (reported.IsSuccess)
        {
            // The audit trail (ADR 0010 D6): who reported what, never the subject or body.
            LogReported(audit, caller.Principal.Id, caller.Principal.Upn, mailbox.Value.Address, categoryName,
                reported.Value.MessageId.Value, reported.Value.InternetMessageId, reported.Value.Sender);
        }
        else
        {
            LogReportFailed(audit, caller.Principal.Id, mailbox.Value.Address, categoryName, reported.Error.Kind);
        }

        return GraphResults.Match(reported, s => GraphResults.Created(
            EmailThreatSubmissionDto.From(s, body.RecipientEmailAddress, body.MessageUrl!), "security/threatSubmission/emailThreats"));
    }

    [LoggerMessage(EventId = 7001, Level = LogLevel.Information,
        Message = "threat.reported by {ReporterId} ({ReporterUpn}) mailbox={Mailbox} category={Category} messageId={MessageId} internetMessageId={InternetMessageId} sender={Sender}")]
    private static partial void LogReported(ILogger logger, string reporterId, string reporterUpn, string mailbox, string category, string messageId, string? internetMessageId, string? sender);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Warning, Message = "threat.report-failed by {ReporterId} mailbox={Mailbox} category={Category} ({Kind})")]
    private static partial void LogReportFailed(ILogger logger, string reporterId, string mailbox, string category, ErrorKind kind);
}
