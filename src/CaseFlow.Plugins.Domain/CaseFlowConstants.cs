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

public static class CustomApiNames
{
    public const string TransitionRequestStatus = "al_TransitionRequestStatus";
    public const string AssignCaseWork = "al_AssignCaseWork";
    public const string SubmitWorkReport = "al_SubmitWorkReport";
    public const string PublishResolution = "al_PublishResolution";
    public const string RequestAdditionalInfo = "al_RequestAdditionalInfo";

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
    ]);
}

public static class Tables
{
    public const string Request = "al_request";
    public const string RequestType = "al_requesttype";
    public const string Assignment = "al_assignment";
    public const string WorkItem = "al_workitem";
    public const string StatusHistory = "al_statushistory";
}

public static class RequestColumns
{
    public const string Id = "al_requestid";
    public const string Name = "al_name";
    public const string Description = "al_description";
    public const string RequestNumber = "al_requestnumber";
    public const string RequestTypeId = "al_requesttypeid";
    public const string ApplicantContactId = "al_applicantcontactid";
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
    public const int Reason = 4000;
}
