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
    /// Register Update with a pre-image named "PreImage".
    /// </summary>
    public class ValidateRequest : PluginBase
    {
        public const string PreImageName = "PreImage";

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
                || !ctx.InputParameters.Contains("Target")
                || !(ctx.InputParameters["Target"] is Entity target))
            {
                return;
            }

            switch (ctx.MessageName)
            {
                case "Create":
                    StampSourceChannel(local, ctx, target);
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
                ResolvedOn = target.GetAttributeValue<DateTime?>(RequestColumns.ResolvedOn),
                ClosedOn = target.GetAttributeValue<DateTime?>(RequestColumns.ClosedOn),
                RequestType = LoadRequestType(svc, target.GetAttributeValue<EntityReference>(RequestColumns.RequestTypeId)),
            };

            RequestValidationRules.ValidateCreate(input, DateTime.UtcNow).ThrowIfInvalid();
        }

        private static void ValidateUpdate(ILocalPluginContext local, IPluginExecutionContext ctx, Entity target)
        {
            // Presence in Target is what counts (an explicit null clears a column). The pre-image is read for the
            // trace and for the US-04.2 rules not yet implemented (immutability, post-resolution locks).
            var hasPreImage = ctx.PreEntityImages.Contains(PreImageName) && ctx.PreEntityImages[PreImageName] != null;
            var trusted = IsTrustedCustomApiContext(ctx);
            local.Trace($"al_request Update columns={target.Attributes.Count} preImage={hasPreImage} trusted={trusted}");

            RequestValidationRules.ValidateUpdate(target.Attributes.Keys.ToArray(), trusted).ThrowIfInvalid();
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
