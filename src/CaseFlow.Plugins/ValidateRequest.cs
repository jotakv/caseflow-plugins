using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Synchronous PreOperation (stage 20) validation of al_request Create and Update (US-04.2, LAW-03).
    ///
    /// The rules live in <see cref="RequestValidationRules"/>. A write is trusted only when the server-side
    /// ParentContext chain contains one of <see cref="CustomApiNames.TrustedForRequestWrites"/>; Depth and caller
    /// input are never used. The chain does not depend on the identity of the write, so the elevated writes of
    /// al_AssignCaseWork, al_TransitionRequestStatus and al_SubmitWorkReport pass while direct Updates of
    /// server-owned columns are refused. On Create by the portal identity it also stamps al_sourcechannel.
    /// Update also freezes the case once it is resolved and its identity once it is submitted; Delete keeps every
    /// request that is not a draft (System Administrator excepted).
    /// Register Update and Delete with a pre-image named "PreImage" holding <see cref="PreImageColumns"/>.
    /// </summary>
    public class ValidateRequest : PluginBase
    {
        public const string PreImageName = "PreImage";

        /// <summary>Columns the Update and Delete pre-image must hold.</summary>
        public static readonly string[] PreImageColumns = { RequestColumns.RequestStatus };

        private static readonly HashSet<string> TrustedMessages =
            new HashSet<string>(CustomApiNames.TrustedForRequestWrites, StringComparer.OrdinalIgnoreCase);

        public ValidateRequest(string unsecureConfiguration, string secureConfiguration)
            : base(typeof(ValidateRequest))
        {
        }

        protected override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));
            var ctx = local.PluginExecutionContext;

            if (!string.Equals(ctx.PrimaryEntityName, Tables.Request, StringComparison.OrdinalIgnoreCase)
                || !ctx.InputParameters.Contains("Target"))
            {
                return;
            }

            if (ctx.MessageName == "Delete" && ctx.InputParameters["Target"] is EntityReference deleted)
            {
                ValidateDelete(local, ctx, deleted);
                return;
            }

            if (!(ctx.InputParameters["Target"] is Entity target)) return;

            switch (ctx.MessageName)
            {
                case "Create":
                    StampSourceChannel(local, ctx, target);
                    BindPortalApplicant(local, ctx, target);
                    ValidateCreate(local.PluginUserService, target);
                    break;
                case "Update":
                    ValidateUpdate(local, ctx, target);
                    break;
            }
        }

        /// <summary>The server, not the payload, decides al_sourcechannel for the portal identity (US-04.2, LAW-04).</summary>
        private static void StampSourceChannel(ILocalPluginContext local, IPluginExecutionContext ctx, Entity target)
        {
            var sys = local.OrgSvcFactory.CreateOrganizationService(null); // the caller may not be able to read roles
            var isPortalCaller = Common.HasAnyRole(sys, ctx.InitiatingUserId, SecurityRoles.PortalIntegration, SecurityRoles.PortalApplicationUser);
            var supplied = Common.Choice<ActorChannel>(target, RequestColumns.SourceChannel);
            var channel = RequestValidationRules.ResolveCreateSourceChannel(isPortalCaller, supplied);
            if (channel == supplied) return;

            target[RequestColumns.SourceChannel] = new OptionSetValue((int)channel.Value);
            local.Trace($"al_sourcechannel set by the server to {(int)channel.Value}.");
        }

        /// <summary>True when an approved CaseFlow Custom API is an ancestor of this pipeline execution.</summary>
        public static bool IsTrustedCustomApiContext(IPluginExecutionContext context)
        {
            for (var parent = context?.ParentContext; parent != null; parent = parent.ParentContext)
            {
                if (parent.MessageName != null && TrustedMessages.Contains(parent.MessageName))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ValidateCreate(IOrganizationService svc, Entity target)
        {
            var input = new RequestCreateInput
            {
                Name = NonBlank(target.GetAttributeValue<string>(RequestColumns.Name)),
                Description = NonBlank(target.GetAttributeValue<string>(RequestColumns.Description)),
                RequestStatus = (RequestStatus?)target.GetAttributeValue<OptionSetValue>(RequestColumns.RequestStatus)?.Value,
                SourceChannel = (ActorChannel?)target.GetAttributeValue<OptionSetValue>(RequestColumns.SourceChannel)?.Value,
                SubmittedOn = target.GetAttributeValue<DateTime?>(RequestColumns.SubmittedOn),
                LastStatusChangedOn = target.GetAttributeValue<DateTime?>(RequestColumns.LastStatusChangedOn),
                ResolvedOn = target.GetAttributeValue<DateTime?>(RequestColumns.ResolvedOn),
                ClosedOn = target.GetAttributeValue<DateTime?>(RequestColumns.ClosedOn),
                RequestType = LoadRequestType(svc, target.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId)),
            };

            RequestValidationRules.ValidateCreate(input, DateTime.UtcNow).ThrowIfInvalid();
        }

        private static void ValidateUpdate(ILocalPluginContext local, IPluginExecutionContext ctx, Entity target)
        {
            // Presence in Target is what counts (an explicit null clears a column).
            var trusted = IsTrustedCustomApiContext(ctx);
            var columns = target.Attributes.Keys.ToArray();
            local.Trace($"al_request Update columns={columns.Length} trusted={trusted}");
            if (trusted) return;

            var current = Current(local, ctx, target.Id);
            var sessionContact = PortalSessionContact(local, ctx);
            if (sessionContact != null)
            {
                if (!TryPortalSubmit(local, ctx, target, columns, current, sessionContact.Value))
                    PortalSubmitRules.RefuseOtherPortalUpdate().ThrowIfInvalid();
                return;
            }

            // Fail closed: the Power Pages identity without a verifiable session contact cannot update a request.
            if (IsPortalApplicationUser(local, ctx)) PortalSubmitRules.RefuseOtherPortalUpdate().ThrowIfInvalid();

            var sendsChannel = columns.Contains(RequestColumns.SourceChannel, StringComparer.OrdinalIgnoreCase);
            RequestValidationRules.ValidateUpdate(new RequestUpdateInput
            {
                Columns = columns,
                IsTrustedCustomApiContext = false,
                CurrentStatus = current == null ? null : Common.Choice<RequestStatus>(current, RequestColumns.RequestStatus),
                IsPortalCaller = sendsChannel && IsPortalCaller(local, ctx),
            }).ThrowIfInvalid();
        }

        private static void ValidateDelete(ILocalPluginContext local, IPluginExecutionContext ctx, EntityReference deleted)
        {
            var current = Current(local, ctx, deleted.Id);
            var status = current == null ? null : Common.Choice<RequestStatus>(current, RequestColumns.RequestStatus);
            if ((status ?? RequestStatus.Draft) == RequestStatus.Draft) return;

            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            var isSystemAdministrator = Common.HasAnyRole(sys, ctx.InitiatingUserId, SecurityRoles.SystemAdministrator);
            RequestValidationRules.ValidateDelete(status, isSystemAdministrator).ThrowIfInvalid();
        }

        /// <summary>The pre-image, or an elevated read when the step was registered without it.</summary>
        private static Entity Current(ILocalPluginContext local, IPluginExecutionContext ctx, Guid id)
        {
            if (ctx.PreEntityImages.Contains(PreImageName) && ctx.PreEntityImages[PreImageName] != null)
            {
                return ctx.PreEntityImages[PreImageName];
            }

            local.Trace($"al_request: no {PreImageName}, reading the row");
            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            return sys.RetrieveMultiple(new QueryExpression(Tables.Request)
            {
                ColumnSet = new ColumnSet(PreImageColumns),
                Criteria = { Conditions = { new ConditionExpression(RequestColumns.Id, ConditionOperator.Equal, id) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
        }

        /// <summary>
        /// A citizen's Draft → Submitted from Power Pages (KB-Q07): the portal session sends only al_requeststatus =
        /// Submitted on its own draft. The applicant must be the session contact (IPluginExecutionContext2.PortalsContactId,
        /// set by the platform, never by the payload). The server stamps the dates and writes the history row with the
        /// contact as actor; the rest of the write goes through unchanged. Returns false when the Update is not one.
        /// </summary>
        private static bool TryPortalSubmit(ILocalPluginContext local, IPluginExecutionContext ctx, Entity target, string[] columns, Entity current, Guid sessionContact)
        {
            if (!columns.Contains(RequestColumns.RequestStatus, StringComparer.OrdinalIgnoreCase)) return false;

            var requested = Common.Choice<RequestStatus>(target, RequestColumns.RequestStatus);
            if (requested != RequestStatus.Submitted) return false;
            local.Trace("al_request: portal submit");

            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            var request = sys.RetrieveMultiple(new QueryExpression(Tables.Request)
            {
                ColumnSet = new ColumnSet(
                    RequestColumns.RequestStatus, RequestColumns.ApplicantContactId, RequestColumns.Name, RequestColumns.Description,
                    RequestColumns.Priority, RequestColumns.RequestTypeId, RequestColumns.RequestNumber, RequestColumns.SubmittedOn),
                Criteria = { Conditions = { new ConditionExpression(RequestColumns.Id, ConditionOperator.Equal, target.Id) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
            if (request == null) return false;

            var input = new PortalSubmitInput
            {
                Columns = columns,
                RequestedStatus = requested,
                IsPortalCaller = true,
                SessionContactId = sessionContact,
                CurrentStatus = current == null
                    ? Common.Choice<RequestStatus>(request, RequestColumns.RequestStatus)
                    : Common.Choice<RequestStatus>(current, RequestColumns.RequestStatus),
                ApplicantContactId = request.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId)?.Id,
                Name = request.GetAttributeValue<string>(RequestColumns.Name),
                Description = request.GetAttributeValue<string>(RequestColumns.Description),
                HasPriority = request.GetAttributeValue<OptionSetValue>(RequestColumns.Priority) != null,
                RequestType = LoadRequestType(sys, request.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId)),
            };
            if (!PortalSubmitRules.IsPortalSubmit(input)) return false;

            var now = DateTime.UtcNow;
            PortalSubmitRules.Validate(input, now).ThrowIfInvalid();

            if (request.GetAttributeValue<DateTime?>(RequestColumns.SubmittedOn) == null) target[RequestColumns.SubmittedOn] = now;
            target[RequestColumns.LastStatusChangedOn] = now;

            Common.WriteStatusHistory(sys, request, RequestStatus.Draft, RequestStatus.Submitted, PortalSubmitRules.Action, null,
                ActorChannel.PowerPages, null, sessionContact, PortalSubmitRules.OperationKey(request.Id), ctx.CorrelationId.ToString(), now);
            return true;
        }

        /// <summary>
        /// The contact of a Power Pages session: set by the platform (IPluginExecutionContext2), never by the payload, and
        /// only for a caller that holds a portal role. Null for every other caller.
        /// </summary>
        private static Guid? PortalSessionContact(ILocalPluginContext local, IPluginExecutionContext ctx)
        {
            if (!(ctx is IPluginExecutionContext2 portal) || !portal.IsPortalsClientCall || portal.PortalsContactId == Guid.Empty) return null;
            return IsPortalCaller(local, ctx) ? portal.PortalsContactId : (Guid?)null;
        }

        /// <summary>A request created from a portal session belongs to that contact: checked, or set when absent (RN-02).</summary>
        private static void BindPortalApplicant(ILocalPluginContext local, IPluginExecutionContext ctx, Entity target)
        {
            var sessionContact = PortalSessionContact(local, ctx);
            if (sessionContact == null) return;

            var applicant = target.GetAttributeValue<EntityReference>(RequestColumns.ApplicantContactId);
            PortalSubmitRules.ValidatePortalCreate(applicant?.Id, sessionContact.Value).ThrowIfInvalid();
            if (applicant == null) target[RequestColumns.ApplicantContactId] = new EntityReference(Common.Contact, sessionContact.Value);
        }

        private static bool IsPortalApplicationUser(ILocalPluginContext local, IPluginExecutionContext ctx)
        {
            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            return Common.HasAnyRole(sys, ctx.InitiatingUserId, SecurityRoles.PortalApplicationUser);
        }

        private static bool IsPortalCaller(ILocalPluginContext local, IPluginExecutionContext ctx)
        {
            var sys = local.OrgSvcFactory.CreateOrganizationService(null);
            return Common.HasAnyRole(sys, ctx.InitiatingUserId, SecurityRoles.PortalIntegration, SecurityRoles.PortalApplicationUser);
        }

        private static RequestTypeSnapshot LoadRequestType(IOrganizationService svc, EntityReference reference)
        {
            if (reference == null || reference.Id == Guid.Empty) return null;

            var row = svc.RetrieveMultiple(new QueryExpression(Tables.RequestType)
            {
                ColumnSet = new ColumnSet(
                    RequestTypeColumns.IsActive, RequestTypeColumns.PortalEnabled,
                    RequestTypeColumns.ValidFrom, RequestTypeColumns.ValidTo, "statecode"),
                Criteria = { Conditions = { new ConditionExpression(RequestTypeColumns.Id, ConditionOperator.Equal, reference.Id) } },
                TopCount = 1,
            }).Entities.FirstOrDefault();
            if (row == null) return null;

            var validFrom = row.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidFrom);
            var validTo = row.GetAttributeValue<DateTime?>(RequestTypeColumns.ValidTo);
            return new RequestTypeSnapshot(
                (row.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0) == 0 && row.GetAttributeValue<bool>(RequestTypeColumns.IsActive),
                row.GetAttributeValue<bool>(RequestTypeColumns.PortalEnabled),
                validFrom == null ? (DateOnly?)null : DateOnly.FromDateTime(validFrom.Value),
                validTo == null ? (DateOnly?)null : DateOnly.FromDateTime(validTo.Value));
        }

        private static string NonBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
