using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;

namespace CaseFlow.Plugins
{
    // US-04.2 validation steps of the CaseFlow child tables. Register each class on Create, Update and Delete of its
    // table: PreOperation (20), synchronous, Update and Delete with a pre-image "PreImage" holding CurrentColumns.

    /// <summary>al_workitem: status, owner, dates and parent only through the Custom APIs; frozen once the case is resolved.</summary>
    public class ValidateWorkItem : TableValidationPlugin
    {
        public static readonly string[] PreImageColumns =
        {
            WorkItemColumns.WorkItemStatus, WorkItemColumns.RequestId,
        };

        public ValidateWorkItem(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateWorkItem), Tables.WorkItem, CustomApiNames.TrustedForWorkItemWrites)
        {
        }

        protected override string[] CurrentColumns => PreImageColumns;

        protected override ValidationResult ValidateCreate(TableWrite write, Entity target)
        {
            if (write.IsTrusted) return WorkItemValidationRules.ValidateCreate(new WorkItemCreateInput(), true);

            var request = target.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId);
            return WorkItemValidationRules.ValidateCreate(new WorkItemCreateInput
            {
                Columns = Columns(target),
                HasRequest = HasReference(request),
                Status = ChoiceOf<WorkItemStatus>(Merged(target, null, WorkItemColumns.WorkItemStatus)),
                RequestStatus = HasReference(request) ? write.RequestStatusOf(request) : null,
            }, false);
        }

        protected override ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current)
        {
            if (write.IsTrusted) return WorkItemValidationRules.ValidateUpdate(new WorkItemUpdateInput(), true);

            return WorkItemValidationRules.ValidateUpdate(new WorkItemUpdateInput
            {
                Columns = Columns(target),
                RequestStatus = write.RequestStatusOf(current?.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId)),
            }, false);
        }

        protected override ValidationResult ValidateDelete(TableWrite write, Entity current)
        {
            if (write.IsSystemAdministrator) return WorkItemValidationRules.ValidateDelete(new WorkItemDeleteInput(), true);

            return WorkItemValidationRules.ValidateDelete(new WorkItemDeleteInput
            {
                Status = current == null ? null : Common.Choice<WorkItemStatus>(current, WorkItemColumns.WorkItemStatus),
                RequestStatus = write.RequestStatusOf(current?.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId)),
            }, false);
        }
    }

    /// <summary>al_workreport: created as a draft by its author; immutable once submitted (RN-12).</summary>
    public class ValidateWorkReport : TableValidationPlugin
    {
        public static readonly string[] PreImageColumns =
        {
            WorkReportColumns.ReportStatus, WorkReportColumns.WorkItemId,
        };

        public ValidateWorkReport(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateWorkReport), Tables.WorkReport, CustomApiNames.TrustedForWorkReportWrites)
        {
        }

        protected override string[] CurrentColumns => PreImageColumns;

        protected override ValidationResult ValidateCreate(TableWrite write, Entity target)
        {
            if (write.IsTrusted) return WorkReportValidationRules.ValidateCreate(new WorkReportCreateInput(), true);

            var workItemRef = target.GetAttributeValue<EntityReference>(WorkReportColumns.WorkItemId);
            var workItem = HasReference(workItemRef)
                ? write.ReadById(Tables.WorkItem, workItemRef.Id, WorkItemColumns.WorkItemStatus, WorkItemColumns.RequestId)
                : null;

            var supersededRef = target.GetAttributeValue<EntityReference>(WorkReportColumns.SupersedesReportId);
            var superseded = HasReference(supersededRef)
                ? write.ReadById(Tables.WorkReport, supersededRef.Id, WorkReportColumns.WorkItemId, WorkReportColumns.VersionNumber)
                : null;

            return WorkReportValidationRules.ValidateCreate(new WorkReportCreateInput
            {
                Columns = Columns(target),
                HasWorkItem = workItem != null,
                Status = ChoiceOf<WorkReportStatus>(Merged(target, null, WorkReportColumns.ReportStatus)),
                VersionNumber = target.GetAttributeValue<int?>(WorkReportColumns.VersionNumber),
                AuthorUserId = target.GetAttributeValue<EntityReference>(WorkReportColumns.AuthorUserId)?.Id,
                CallerUserId = write.CallerId,
                HasSupersededReport = HasReference(supersededRef),
                SupersededReportIsSameWorkItem = superseded != null && workItem != null
                    && superseded.GetAttributeValue<EntityReference>(WorkReportColumns.WorkItemId)?.Id == workItem.Id,
                SupersededVersionNumber = superseded?.GetAttributeValue<int?>(WorkReportColumns.VersionNumber),
                WorkItemStatus = workItem == null ? null : Common.Choice<WorkItemStatus>(workItem, WorkItemColumns.WorkItemStatus),
                RequestStatus = write.RequestStatusOf(workItem?.GetAttributeValue<EntityReference>(WorkItemColumns.RequestId)),
            }, false);
        }

        protected override ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current)
        {
            if (write.IsTrusted) return WorkReportValidationRules.ValidateUpdate(new WorkReportUpdateInput(), true);

            return WorkReportValidationRules.ValidateUpdate(new WorkReportUpdateInput
            {
                Columns = Columns(target),
                CurrentStatus = current == null ? null : Common.Choice<WorkReportStatus>(current, WorkReportColumns.ReportStatus),
            }, false);
        }

        protected override ValidationResult ValidateDelete(TableWrite write, Entity current)
        {
            var status = current == null ? null : Common.Choice<WorkReportStatus>(current, WorkReportColumns.ReportStatus);
            if (status == null || status == WorkReportStatus.Draft) return WorkReportValidationRules.ValidateDelete(status, false);
            return WorkReportValidationRules.ValidateDelete(status, write.IsSystemAdministrator);
        }
    }

    /// <summary>al_assignment: written only by al_AssignCaseWork; exactly one assignee; kept as history.</summary>
    public class ValidateAssignment : TableValidationPlugin
    {
        public static readonly string[] PreImageColumns =
        {
            AssignmentColumns.AssigneeUserId, AssignmentColumns.AssigneeTeamId,
            AssignmentColumns.AssignmentRole, AssignmentColumns.WorkItemId,
        };

        public ValidateAssignment(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateAssignment), Tables.Assignment, CustomApiNames.TrustedForAssignmentWrites)
        {
        }

        protected override string[] CurrentColumns => PreImageColumns;

        protected override ValidationResult ValidateCreate(TableWrite write, Entity target)
            => AssignmentValidationRules.ValidateCreate(ValuesOf(target, null), write.IsTrusted);

        protected override ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current)
            => AssignmentValidationRules.ValidateUpdate(Columns(target), ValuesOf(target, current), write.IsTrusted);

        protected override ValidationResult ValidateDelete(TableWrite write, Entity current)
            => AssignmentValidationRules.ValidateDelete(write.IsSystemAdministrator);

        private static AssignmentValues ValuesOf(Entity target, Entity current) => new AssignmentValues
        {
            HasAssigneeUser = HasReference(Merged(target, current, AssignmentColumns.AssigneeUserId)),
            HasAssigneeTeam = HasReference(Merged(target, current, AssignmentColumns.AssigneeTeamId)),
            Role = ChoiceOf<AssignmentRole>(Merged(target, current, AssignmentColumns.AssignmentRole)),
            HasWorkItem = HasReference(Merged(target, current, AssignmentColumns.WorkItemId)),
        };
    }

    /// <summary>al_review: created only by al_ReviewWorkReport; immutable (RN-13).</summary>
    public class ValidateReview : TableValidationPlugin
    {
        public ValidateReview(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateReview), Tables.Review, CustomApiNames.TrustedForReviewWrites)
        {
        }

        protected override string[] CurrentColumns => new[] { ReviewColumns.ReviewDecision };

        protected override ValidationResult ValidateCreate(TableWrite write, Entity target)
            => ReviewValidationRules.ValidateCreate(new ReviewCreateInput
            {
                HasWorkReport = HasReference(target.GetAttributeValue<EntityReference>(ReviewColumns.WorkReportId)),
                Decision = ChoiceOf<ReviewDecision>(Merged(target, null, ReviewColumns.ReviewDecision)),
                ReturnReason = target.GetAttributeValue<string>(ReviewColumns.ReturnReason),
            }, write.IsTrusted);

        protected override ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current)
            => ReviewValidationRules.ValidateUpdate(Columns(target), write.IsTrusted);

        protected override ValidationResult ValidateDelete(TableWrite write, Entity current)
            => ReviewValidationRules.ValidateDelete(write.IsSystemAdministrator);
    }

    /// <summary>al_resolution: created and changed only by al_PublishResolution (RN-14, RN-16).</summary>
    public class ValidateResolution : TableValidationPlugin
    {
        public ValidateResolution(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateResolution), Tables.Resolution, CustomApiNames.TrustedForResolutionWrites)
        {
        }

        protected override string[] CurrentColumns => new[] { ResolutionColumns.IsPublished };

        protected override ValidationResult ValidateCreate(TableWrite write, Entity target)
            => ResolutionValidationRules.ValidateCreate(new ResolutionCreateInput
            {
                HasRequest = HasReference(target.GetAttributeValue<EntityReference>(ResolutionColumns.RequestId)),
                EffectiveFrom = DateOf(target, ResolutionColumns.EffectiveFrom),
                EffectiveTo = DateOf(target, ResolutionColumns.EffectiveTo),
            }, write.IsTrusted);

        protected override ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current)
            => ResolutionValidationRules.ValidateUpdate(Columns(target), write.IsTrusted);

        protected override ValidationResult ValidateDelete(TableWrite write, Entity current)
            => ResolutionValidationRules.ValidateDelete(write.IsSystemAdministrator);

        private static DateOnly? DateOf(Entity target, string column)
        {
            var value = target.GetAttributeValue<DateTime?>(column);
            return value == null ? (DateOnly?)null : DateOnly.FromDateTime(value.Value);
        }
    }
}
