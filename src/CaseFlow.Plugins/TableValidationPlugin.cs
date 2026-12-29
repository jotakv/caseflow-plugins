using CaseFlow.Plugins.Domain;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins
{
    /// <summary>
    /// Base of the US-04.2 validation steps: synchronous PreOperation (stage 20) on Create, Update and Delete of one
    /// table. The rules live in the Domain; this class only reads the Target, the pre-image and parent rows.
    ///
    /// - A write is trusted only when the server-side ParentContext chain contains one of the Custom APIs allowed for
    ///   the table. Depth and caller input are never used.
    /// - Update and Delete need a pre-image named "PreImage". If it is missing the row is read with the elevated
    ///   service, so a registration mistake costs a query, not a hole.
    /// - Every read uses the elevated service: the caller may not be able to read the parent rows (F-01, F-04).
    /// </summary>
    public abstract class TableValidationPlugin : PluginBase
    {
        public const string PreImageName = "PreImage";

        private readonly string _table;
        private readonly HashSet<string> _trusted;

        internal TableValidationPlugin(Type pluginClass, string table, IEnumerable<string> trustedCustomApis)
            : base(pluginClass)
        {
            _table = table;
            _trusted = new HashSet<string>(trustedCustomApis, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>True when one of the given Custom APIs is an ancestor of this pipeline execution.</summary>
        public static bool IsTrustedContext(IPluginExecutionContext context, ICollection<string> trustedMessages)
        {
            for (var parent = context?.ParentContext; parent != null; parent = parent.ParentContext)
            {
                if (parent.MessageName != null && trustedMessages.Contains(parent.MessageName))
                {
                    return true;
                }
            }

            return false;
        }

        protected sealed override void ExecuteDataversePlugin(ILocalPluginContext local)
        {
            if (local == null) throw new ArgumentNullException(nameof(local));
            var ctx = local.PluginExecutionContext;
            if (!string.Equals(ctx.PrimaryEntityName, _table, StringComparison.OrdinalIgnoreCase)
                || !ctx.InputParameters.Contains("Target"))
            {
                return;
            }

            var write = new TableWrite(local, _table, CurrentColumns, IsTrustedContext(ctx, _trusted));
            local.Trace($"{_table} {ctx.MessageName} trusted={write.IsTrusted}");
            switch (ctx.MessageName)
            {
                case "Create" when ctx.InputParameters["Target"] is Entity created:
                    ValidateCreate(write, created).ThrowIfInvalid();
                    break;
                case "Update" when ctx.InputParameters["Target"] is Entity updated:
                    ValidateUpdate(write, updated, write.Current(updated.Id)).ThrowIfInvalid();
                    break;
                case "Delete" when ctx.InputParameters["Target"] is EntityReference deleted:
                    ValidateDelete(write, write.Current(deleted.Id)).ThrowIfInvalid();
                    break;
            }
        }

        protected abstract ValidationResult ValidateCreate(TableWrite write, Entity target);

        /// <param name="current">The row before the Update (pre-image or elevated read); null if not found.</param>
        protected abstract ValidationResult ValidateUpdate(TableWrite write, Entity target, Entity current);

        protected abstract ValidationResult ValidateDelete(TableWrite write, Entity current);

        /// <summary>Columns read when the pre-image is missing; also the attributes the pre-image must contain.</summary>
        protected abstract string[] CurrentColumns { get; }

        /// <summary>The services and context of one validation, with lazy elevated lookups.</summary>
        protected internal sealed class TableWrite
        {
            private readonly ILocalPluginContext _local;
            private readonly string _table;
            private readonly string[] _currentColumns;
            private IOrganizationService _sys;
            private bool? _isSystemAdministrator;

            internal TableWrite(ILocalPluginContext local, string table, string[] currentColumns, bool isTrusted)
            {
                _local = local;
                _table = table;
                _currentColumns = currentColumns;
                IsTrusted = isTrusted;
            }

            public bool IsTrusted { get; }

            public IPluginExecutionContext Context => _local.PluginExecutionContext;

            public Guid CallerId => Context.InitiatingUserId;

            /// <summary>Elevated service, created on first use.</summary>
            public IOrganizationService Sys => _sys ?? (_sys = _local.OrgSvcFactory.CreateOrganizationService(null));

            /// <summary>Platform System Administrator: keeps Delete for test-data hygiene, nothing else.</summary>
            public bool IsSystemAdministrator => _isSystemAdministrator
                ?? (bool)(_isSystemAdministrator = Common.HasAnyRole(Sys, CallerId, SecurityRoles.SystemAdministrator));

            public bool HasAnyRole(params string[] roleNames) => Common.HasAnyRole(Sys, CallerId, roleNames);

            /// <summary>The row before the write: the pre-image, or an elevated read of the plug-in's columns.</summary>
            public Entity Current(Guid id)
            {
                if (Context.PreEntityImages.Contains(PreImageName) && Context.PreEntityImages[PreImageName] != null)
                {
                    return Context.PreEntityImages[PreImageName];
                }

                _local.Trace($"{_table}: no {PreImageName}, reading the row");
                return ReadById(_table, id, _currentColumns);
            }

            /// <summary>Active or inactive row by id, or null.</summary>
            public Entity ReadById(string table, Guid id, params string[] columns)
            {
                if (id == Guid.Empty) return null;
                return Sys.RetrieveMultiple(new QueryExpression(table)
                {
                    ColumnSet = new ColumnSet(columns),
                    Criteria = { Conditions = { new ConditionExpression(table + "id", ConditionOperator.Equal, id) } },
                    TopCount = 1,
                }).Entities.FirstOrDefault();
            }

            /// <summary>al_requeststatus of a request, or null when the reference is empty or the row is missing.</summary>
            public RequestStatus? RequestStatusOf(EntityReference request)
            {
                if (request == null) return null;
                var row = ReadById(Tables.Request, request.Id, RequestColumns.RequestStatus);
                return row == null ? (RequestStatus?)null : Common.Choice<RequestStatus>(row, RequestColumns.RequestStatus);
            }
        }

        // ---- Value helpers

        /// <summary>The value the row will have: the Target's when present (even null), otherwise the current one.</summary>
        protected static object Merged(Entity target, Entity current, string column)
        {
            if (target != null && target.Contains(column)) return target[column];
            return current != null && current.Contains(column) ? current[column] : null;
        }

        protected static bool HasReference(object value) => value is EntityReference reference && reference.Id != Guid.Empty;

        protected static T? ChoiceOf<T>(object value) where T : struct, Enum
            => value is OptionSetValue option ? (T)Enum.ToObject(typeof(T), option.Value) : (T?)null;

        protected static string[] Columns(Entity target) => target.Attributes.Keys.ToArray();
    }
}
