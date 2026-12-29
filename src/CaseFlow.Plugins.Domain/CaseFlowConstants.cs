namespace CaseFlow.Plugins.Domain;

/// <summary>Global Choice <c>al_requeststatus</c>. Independent of statecode/statuscode (ADR-005).</summary>
public enum RequestStatus
{
    Draft = 120910000,
    Submitted = 120910001,
    AssignedToOfficer = 120910002,
    InReview = 120910003,
    MoreInformationRequired = 120910004,
    AssignedToTechnician = 120910005,
    InProgress = 120910006,
    WorkCompleted = 120910007,
    ReturnedToTechnician = 120910008,
    PendingFinalDecision = 120910009,
    Approved = 120910010,
    Rejected = 120910011,
    Closed = 120910012,
}

/// <summary>Global Choice <c>al_channel</c>. Informative context: it never grants identity or privileges.</summary>
public enum ActorChannel
{
    PowerPages = 120910000,
    ModelDrivenApp = 120910001,
    CanvasApp = 120910002,
    PowerAutomate = 120910003,
    Integration = 120910004,
    Administration = 120910005,
}

/// <summary>Global Choice <c>al_assignmentrole</c>.</summary>
public enum AssignmentRole
{
    Officer = 120910000,
    Technician = 120910001,
    Approver = 120910002,
    Reviewer = 120910003,
}

/// <summary>Global Choice <c>al_assignmentstatus</c>.</summary>
public enum AssignmentStatus
{
    Active = 120910000,
    Completed = 120910001,
    Superseded = 120910002,
    Cancelled = 120910003,
}

/// <summary>Global Choice <c>al_workitemstatus</c>.</summary>
public enum WorkItemStatus
{
    Pending = 120910000,
    Assigned = 120910001,
    InProgress = 120910002,
    Submitted = 120910003,
    Returned = 120910004,
    Accepted = 120910005,
    Cancelled = 120910006,
}

/// <summary>Global Choice <c>al_reportstatus</c>.</summary>
public enum WorkReportStatus
{
    Draft = 120910000,
    Submitted = 120910001,
    Accepted = 120910002,
    Superseded = 120910003,
}

/// <summary>Global Choice <c>al_reviewdecision</c>.</summary>
public enum ReviewDecision
{
    Accepted = 120910000,
    ReturnedForCorrection = 120910001,
}

/// <summary>Global Choice <c>al_decision</c> of <c>al_resolution</c>.</summary>
public enum ResolutionDecision
{
    Approved = 120910000,
    Rejected = 120910001,
}

/// <summary>
/// Global Choice <c>al_workresult</c> (column <c>al_result</c>). The values are the contract; the schema labels
/// are Positive, Negative, Conditional and Inconclusive, in this order.
/// </summary>
public enum WorkReportResult
{
    Compliant = 120910000,
    NonCompliant = 120910001,
    WithObservations = 120910002,
    Inconclusive = 120910003,
}

/// <summary>The six "CaseFlow - *" Dataverse security roles. Values are local flags, not Dataverse identifiers.</summary>
[Flags]
public enum CaseFlowRole
{
    None = 0,
    Administrator = 1,
    Approver = 2,
    Officer = 4,
    Reviewer = 8,
    Technician = 16,
    PortalIntegration = 32,
}

public static class CaseFlowRoleNames
{
    public const string Administrator = "CaseFlow - Administrator";
    public const string Approver = "CaseFlow - Approver";
    public const string Officer = "CaseFlow - Officer";
    public const string Reviewer = "CaseFlow - Reviewer";
    public const string Technician = "CaseFlow - Technician";
    public const string PortalIntegration = "CaseFlow - Portal & Integration";

    /// <summary>Maps a Dataverse role name to its flag; unrelated roles map to <see cref="CaseFlowRole.None"/>.</summary>
    public static CaseFlowRole Parse(string? roleName) => roleName switch
    {
        Administrator => CaseFlowRole.Administrator,
        Approver => CaseFlowRole.Approver,
        Officer => CaseFlowRole.Officer,
        Reviewer => CaseFlowRole.Reviewer,
        Technician => CaseFlowRole.Technician,
        PortalIntegration => CaseFlowRole.PortalIntegration,
        _ => CaseFlowRole.None,
    };
}

/// <summary>Role names checked on the server by the plug-ins (see also <see cref="CaseFlowRoleNames"/>).</summary>
public static class SecurityRoles
{
    /// <summary>Held by the Power Pages application user and the integration identities.</summary>
    public const string PortalIntegration = CaseFlowRoleNames.PortalIntegration;

    /// <summary>Built-in Power Pages application user role held by site identities such as # Portals-CaseFlow 3.</summary>
    public const string PortalApplicationUser = "Portal Application User";

    /// <summary>Platform role, accepted by the operations deployed in DEV.</summary>
    public const string SystemAdministrator = "System Administrator";
}

public static class CustomApiNames
{
    public const string TransitionRequestStatus = "al_TransitionRequestStatus";
    public const string AssignCaseWork = "al_AssignCaseWork";
    public const string SubmitWorkReport = "al_SubmitWorkReport";
    public const string PublishResolution = "al_PublishResolution";
    public const string RequestAdditionalInfo = "al_RequestAdditionalInfo";
    public const string SubmitInformationResponse = "al_SubmitInformationResponse";
    public const string ReviewWorkReport = "al_ReviewWorkReport";

    /// <summary>
    /// Custom APIs whose own pipeline may write the server-owned al_request columns (US-04.2). Matched against
    /// the server-side ParentContext chain, never against caller input.
    /// </summary>
    public static IReadOnlyList<string> TrustedForRequestWrites { get; } = Array.AsReadOnly(
    [
        TransitionRequestStatus,
        AssignCaseWork,
        SubmitWorkReport,
        PublishResolution,
        RequestAdditionalInfo,
        ReviewWorkReport,
    ]);

    /// <summary>Custom APIs that may write al_workitem outside the ordinary columns (US-04.2).</summary>
    public static IReadOnlyList<string> TrustedForWorkItemWrites { get; } = Array.AsReadOnly(
    [
        AssignCaseWork,
        TransitionRequestStatus,
        SubmitWorkReport,
        ReviewWorkReport,
    ]);

    /// <summary>Custom APIs that may submit, accept or supersede al_workreport rows (US-04.2, US-04.4).</summary>
    public static IReadOnlyList<string> TrustedForWorkReportWrites { get; } = Array.AsReadOnly(
    [
        SubmitWorkReport,
        ReviewWorkReport,
    ]);

    /// <summary>The only Custom API that creates or changes al_assignment rows (US-04.3).</summary>
    public static IReadOnlyList<string> TrustedForAssignmentWrites { get; } = Array.AsReadOnly(
    [
        AssignCaseWork,
    ]);

    /// <summary>The only Custom API that creates al_review rows (US-04.4).</summary>
    public static IReadOnlyList<string> TrustedForReviewWrites { get; } = Array.AsReadOnly(
    [
        ReviewWorkReport,
    ]);

    /// <summary>The only Custom API that creates or changes al_resolution rows (US-04.5).</summary>
    public static IReadOnlyList<string> TrustedForResolutionWrites { get; } = Array.AsReadOnly(
    [
        PublishResolution,
    ]);
}

public static class Tables
{
    public const string Request = "al_request";
    public const string RequestType = "al_requesttype";
    public const string Assignment = "al_assignment";
    public const string WorkItem = "al_workitem";
    public const string StatusHistory = "al_statushistory";
    public const string WorkReport = "al_workreport";
    public const string Resolution = "al_resolution";
    public const string Review = "al_review";
    public const string CommunicationLog = "al_communicationlog";
    public const string InformationRequest = "al_informationrequest";
}

/// <summary>Global Choice <c>al_informationstatus</c> of <c>al_informationrequest</c>.</summary>
public enum InformationRequestStatus
{
    Open = 120910000,
    Responded = 120910001,
    Cancelled = 120910002,
    Expired = 120910003,
}

public static class InformationRequestColumns
{
    public const string Id = "al_informationrequestid";
    public const string RequestId = "al_requestid";
    public const string Status = "al_informationstatus";
}

/// <summary>Platform columns present on every user- or organization-owned table.</summary>
public static class PlatformColumns
{
    public const string OwnerId = "ownerid";
    public const string StateCode = "statecode";
    public const string StatusCode = "statuscode";

    /// <summary>Columns the platform may add to a Target on its own; they are never business changes.</summary>
    public static IReadOnlyList<string> NonBusiness { get; } = Array.AsReadOnly(
    [
        "modifiedon",
        "modifiedby",
        "modifiedonbehalfby",
        "overriddencreatedon",
        "importsequencenumber",
        "timezoneruleversionnumber",
        "utcconversiontimezonecode",
    ]);
}

public static class RequestColumns
{
    public const string Id = "al_requestid";
    public const string Name = "al_name";
    public const string Description = "al_description";
    public const string RequestNumber = "al_requestnumber";
    public const string RequestTypeId = "al_requesttypeid";
    public const string ApplicantContactId = "al_applicantcontactid";
    public const string ApplicantAccountId = "al_applicantaccountid";
    public const string SourceChannel = "al_sourcechannel";
    public const string Priority = "al_priority";
    public const string RequestStatus = "al_requeststatus";
    public const string ReceivedOn = "al_receivedon";
    public const string SubmittedOn = "al_submittedon";
    public const string LastStatusChangedOn = "al_laststatuschangedon";
    public const string ResolvedOn = "al_resolvedon";
    public const string ClosedOn = "al_closedon";
}

public static class RequestTypeColumns
{
    public const string Id = "al_requesttypeid";
    public const string IsActive = "al_isactive";
    public const string PortalEnabled = "al_portalenabled";
    public const string ValidFrom = "al_validfrom";
    public const string ValidTo = "al_validto";
    public const string RequiresTechnicalWork = "al_requirestechnicalwork";
    public const string AllowsAdditionalInfo = "al_allowsadditionalinfo";
}

public static class AssignmentColumns
{
    public const string Id = "al_assignmentid";
    public const string Name = "al_name";
    public const string RequestId = "al_requestid";
    public const string WorkItemId = "al_workitemid";
    public const string AssignmentRole = "al_assignmentrole";
    public const string AssignmentStatus = "al_assignmentstatus";
    public const string AssigneeUserId = "al_assigneeuserid";
    public const string AssigneeTeamId = "al_assigneeteamid";
    public const string AssignmentKey = "al_assignmentkey";
    public const string AssignedOn = "al_assignedon";
    public const string AssignedByUserId = "al_assignedbyuserid";
    public const string EndedOn = "al_endedon";
    public const string Reason = "al_reason";
    public const string Sequence = "al_sequence";
}

public static class WorkItemColumns
{
    public const string Id = "al_workitemid";
    public const string RequestId = "al_requestid";
    public const string WorkItemStatus = "al_workitemstatus";
    public const string AssignedOn = "al_assignedon";
    public const string StartedOn = "al_startedon";
    public const string SubmittedOn = "al_submittedon";
    public const string CompletedOn = "al_completedon";
}

public static class WorkReportColumns
{
    public const string Id = "al_workreportid";
    public const string Name = "al_name";
    public const string WorkItemId = "al_workitemid";
    public const string ReportStatus = "al_reportstatus";
    public const string VersionNumber = "al_versionnumber";
    public const string ClientOperationId = "al_clientoperationid";
    public const string Result = "al_result";
    public const string Summary = "al_summary";
    public const string Findings = "al_findings";
    public const string Recommendation = "al_recommendation";
    public const string AuthorUserId = "al_authoruserid";
    public const string SupersedesReportId = "al_supersedesreportid";
    public const string SubmittedOn = "al_submittedon";
}

public static class ResolutionColumns
{
    public const string Id = "al_resolutionid";
    public const string Name = "al_name";
    public const string Reason = "al_reason";
    public const string PublicMessage = "al_publicmessage";
    public const string InternalNotes = "al_internalnotes";
    public const string RequestId = "al_requestid";
    public const string IsCurrent = "al_iscurrent";
    public const string IsPublished = "al_ispublished";
    public const string PublishedOn = "al_publishedon";
    public const string Decision = "al_decision";
    public const string DecidedByUserId = "al_decidedbyuserid";
    public const string DecidedOn = "al_decidedon";
    public const string EffectiveFrom = "al_effectivefrom";
    public const string EffectiveTo = "al_effectiveto";
    public const string VersionNumber = "al_versionnumber";
    public const string SupersedesResolutionId = "al_supersedesresolutionid";
}

public static class ReviewColumns
{
    public const string Id = "al_reviewid";
    public const string Name = "al_name";
    public const string Comments = "al_comments";
    public const string WorkReportId = "al_workreportid";
    public const string ReviewDecision = "al_reviewdecision";
    public const string ReturnReason = "al_returnreason";
    public const string ReviewerUserId = "al_revieweruserid";
    public const string ReviewedOn = "al_reviewedon";
}

public static class CommunicationLogColumns
{
    public const string Id = "al_communicationlogid";
    public const string RequestId = "al_requestid";
    public const string IdempotencyKey = "al_idempotencykey";

    /// <summary>Prefix of the key written when the resolution is communicated to the applicant (US-05.4).</summary>
    public const string ResolvedKeyPrefix = "RESOLVED|";
}

public static class StatusHistoryColumns
{
    public const string Id = "al_statushistoryid";
    public const string Name = "al_name";
    public const string RequestId = "al_requestid";
    public const string FromStatus = "al_fromstatus";
    public const string ToStatus = "al_tostatus";
    public const string Action = "al_action";
    public const string Reason = "al_reason";
    public const string ActorUserId = "al_actoruserid";
    public const string ActorContactId = "al_actorcontactid";
    public const string ActorChannel = "al_actorchannel";
    public const string ChangedOn = "al_changedon";
    public const string Sequence = "al_sequence";
    public const string CorrelationId = "al_correlationid";
    public const string OperationKey = "al_operationkey";
}

/// <summary>Column sizes shared by the Custom API contracts and al_statushistory / al_assignment.</summary>
public static class MaxLengths
{
    public const int HistoryName = 150;
    public const int Action = 100;
    public const int CorrelationId = 100;
    public const int OperationKey = 200;
    public const int ClientOperationId = 100;
    public const int AssignmentName = 150;
    public const int Reason = 4000;
    public const int ResolutionText = 4000;
    public const int RecordName = 150;
}
