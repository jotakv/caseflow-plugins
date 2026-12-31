using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.ServiceModel;
using System.Xml.Linq;
using CaseFlow.Plugins.Domain;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace CaseFlow.Plugins.AdapterTests
{
    /// <summary>One call received by the fake organization service.</summary>
    public sealed class RecordedCall
    {
        public RecordedCall(bool elevated, string message, string table, Entity target)
        {
            Elevated = elevated;
            Message = message;
            Table = table;
            Target = target;
        }

        /// <summary>True for <c>sys</c> (CreateOrganizationService(null)), false for <c>svc</c> (a user id).</summary>
        public bool Elevated { get; }

        /// <summary>Create, Update or RetrieveMultiple.</summary>
        public string Message { get; }
        public string Table { get; }

        /// <summary>Written row; null for reads.</summary>
        public Entity Target { get; }
    }

    /// <summary>
    /// In-memory Dataverse shared by both identities. It enforces what the regressions are about: which identity runs
    /// each call, alternate keys and row versions. It only supports the queries the plug-ins use.
    /// </summary>
    public sealed class FakeDataverse
    {
        private const int DuplicateAlternateKey = unchecked((int)0x80060892);
        private const int ConcurrencyVersionMismatch = unchecked((int)0x80060882);
        private const int PrivilegeDenied = unchecked((int)0x80040220);

        private readonly Dictionary<string, Dictionary<Guid, Entity>> _tables = new Dictionary<string, Dictionary<Guid, Entity>>();
        private readonly Dictionary<Guid, HashSet<string>> _roles = new Dictionary<Guid, HashSet<string>>();
        private long _version = 1000;

        public List<RecordedCall> Calls { get; } = new List<RecordedCall>();

        /// <summary>Privileges missing for the caller: (message, table) refused on <c>svc</c>.</summary>
        public List<Func<string, string, bool>> RefuseOnCaller { get; } = new List<Func<string, string, bool>>();

        /// <summary>Invoked before every call with its recorded data; may throw or change rows.</summary>
        public Action<RecordedCall> BeforeCall { get; set; }

        /// <summary>Users without Write access to al_request.</summary>
        public HashSet<Guid> UsersWithoutRequestWrite { get; } = new HashSet<Guid>();

        public IEnumerable<RecordedCall> Writes => Calls.Where(c => c.Message != "RetrieveMultiple");

        public void GrantRole(Guid userId, string roleName)
        {
            if (!_roles.TryGetValue(userId, out var names)) _roles[userId] = names = new HashSet<string>(StringComparer.Ordinal);
            names.Add(roleName);
        }

        /// <summary>Seeds a row without recording a call.</summary>
        public Guid Seed(string table, params (string Column, object Value)[] columns)
        {
            var row = new Entity(table, Guid.NewGuid());
            foreach (var (column, value) in columns) row[column] = value;
            Store(row);
            return row.Id;
        }

        public Entity Row(string table, Guid id) => Table(table)[id];

        public IReadOnlyList<Entity> Rows(string table) => Table(table).Values.ToList();

        public void Set(string table, Guid id, string column, object value)
        {
            Row(table, id)[column] = value;
            Row(table, id).RowVersion = NextVersion();
        }

        public static FaultException<OrganizationServiceFault> Fault(int errorCode, string message)
            => new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = errorCode, Message = message }, new FaultReason(message));

        // ---- Operations, called by RecordingOrgService

        internal Guid Create(bool elevated, Entity target)
        {
            Before(elevated, "Create", target.LogicalName, target);
            var row = Copy(target);
            if (row.Id == Guid.Empty) row.Id = Guid.NewGuid();
            RequireUnique(row, StatusHistoryColumns.OperationKey, Tables.StatusHistory);
            RequireUnique(row, AssignmentColumns.AssignmentKey, Tables.Assignment);
            Store(row);
            return row.Id;
        }

        internal void Update(bool elevated, Entity target, bool matchRowVersion = false)
        {
            Before(elevated, "Update", target.LogicalName, target);
            var row = Row(target.LogicalName, target.Id);
            if (matchRowVersion && row.RowVersion != target.RowVersion) throw Fault(ConcurrencyVersionMismatch, "The version does not match.");
            foreach (var column in target.Attributes) row[column.Key] = column.Value;
            row.RowVersion = NextVersion();
        }

        internal EntityCollection Query(bool elevated, QueryBase query)
        {
            if (query is FetchExpression fetch)
            {
                Before(elevated, "RetrieveMultiple", "role", null);
                return QueryRoles(XDocument.Parse(fetch.Query));
            }

            var expression = (QueryExpression)query;
            Before(elevated, "RetrieveMultiple", expression.EntityName, null);
            var rows = Table(expression.EntityName).Values.Where(row => expression.Criteria.Conditions.All(c => Matches(row, c)));
            foreach (var order in expression.Orders)
            {
                rows = order.OrderType == OrderType.Descending
                    ? rows.OrderByDescending(row => Comparable(row, order.AttributeName))
                    : rows.OrderBy(row => Comparable(row, order.AttributeName));
            }

            if (expression.TopCount != null) rows = rows.Take(expression.TopCount.Value);
            return new EntityCollection(rows.Select(row => Project(row, expression.ColumnSet)).ToList());
        }

        internal bool HasRequestWrite(Guid userId) => !UsersWithoutRequestWrite.Contains(userId);

        // ---- Internals

        private void Before(bool elevated, string message, string table, Entity target)
        {
            var call = new RecordedCall(elevated, message, table, target == null ? null : Copy(target));
            Calls.Add(call);
            if (!elevated && RefuseOnCaller.Any(refuses => refuses(message, table)))
                throw Fault(PrivilegeDenied, $"Principal user is missing prv{message}{table} privilege");
            BeforeCall?.Invoke(call);
        }

        /// <summary>Direct roles only. Reading the names back from the XML also proves they were escaped.</summary>
        private EntityCollection QueryRoles(XDocument fetch)
        {
            var result = new EntityCollection();
            if (fetch.Descendants("link-entity").Any(l => (string)l.Attribute("name") == "teamroles")) return result;

            var userId = (Guid)fetch.Descendants("condition").Single(c => (string)c.Attribute("attribute") == "systemuserid").Attribute("value");
            if (_roles.TryGetValue(userId, out var names) && fetch.Descendants("value").Any(v => names.Contains(v.Value)))
                result.Entities.Add(new Entity("role", Guid.NewGuid()));
            return result;
        }

        private Dictionary<Guid, Entity> Table(string name)
        {
            if (!_tables.TryGetValue(name, out var rows)) _tables[name] = rows = new Dictionary<Guid, Entity>();
            return rows;
        }

        private void Store(Entity row)
        {
            row[row.LogicalName + "id"] = row.Id;
            if (!row.Contains("statecode")) row["statecode"] = new OptionSetValue(0);
            row.RowVersion = NextVersion();
            Table(row.LogicalName)[row.Id] = row;
        }

        private void RequireUnique(Entity row, string column, string table)
        {
            if (row.LogicalName == table && row.Contains(column) && Table(table).Values.Any(r => Equals(Raw(r, column), row[column])))
                throw Fault(DuplicateAlternateKey, "A record that has the attribute values already exists.");
        }

        private string NextVersion() => (++_version).ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static Entity Copy(Entity source)
        {
            var copy = new Entity(source.LogicalName, source.Id) { RowVersion = source.RowVersion };
            foreach (var column in source.Attributes) copy[column.Key] = column.Value;
            return copy;
        }

        /// <summary>Returns only the requested columns, so a plug-in reading one it did not ask for sees null.</summary>
        private static Entity Project(Entity row, ColumnSet columns)
        {
            var result = new Entity(row.LogicalName, row.Id) { RowVersion = row.RowVersion };
            foreach (var column in columns.Columns.Where(c => Raw(row, c) != null)) result[column] = row[column];
            return result;
        }

        private static bool Matches(Entity row, ConditionExpression condition)
        {
            var actual = Raw(row, condition.AttributeName);
            var expected = condition.Values.Count > 0 ? condition.Values[0] : null;
            switch (condition.Operator)
            {
                case ConditionOperator.Equal: return Equals(actual, expected);
                case ConditionOperator.NotEqual: return !Equals(actual, expected);
                case ConditionOperator.Null: return actual == null;
                case ConditionOperator.BeginsWith: return actual is string text && text.StartsWith((string)expected, StringComparison.OrdinalIgnoreCase);
                default: throw new NotSupportedException($"Operator {condition.Operator} is not supported by the fake.");
            }
        }

        private static IComparable Comparable(Entity row, string column) => Raw(row, column) as IComparable;

        private static object Raw(Entity row, string column)
        {
            var value = row.Contains(column) ? row[column] : null;
            if (value is EntityReference reference) return reference.Id;
            if (value is OptionSetValue option) return option.Value;
            return value;
        }
    }

    /// <summary>IOrganizationService bound to one identity; every call is recorded in the shared store.</summary>
    public sealed class RecordingOrgService : IOrganizationService
    {
        private readonly FakeDataverse _store;
        private readonly bool _elevated;

        public RecordingOrgService(FakeDataverse store, bool elevated)
        {
            _store = store;
            _elevated = elevated;
        }

        public Guid Create(Entity entity) => _store.Create(_elevated, entity);

        public void Update(Entity entity) => _store.Update(_elevated, entity);

        public EntityCollection RetrieveMultiple(QueryBase query) => _store.Query(_elevated, query);

        public OrganizationResponse Execute(OrganizationRequest request)
        {
            switch (request)
            {
                case UpdateRequest update:
                    _store.Update(_elevated, update.Target, update.ConcurrencyBehavior == ConcurrencyBehavior.IfRowVersionMatches);
                    return new UpdateResponse();
                case RetrievePrincipalAccessRequest access:
                    var rights = _store.HasRequestWrite(access.Principal.Id) ? AccessRights.ReadAccess | AccessRights.WriteAccess : AccessRights.ReadAccess;
                    return new RetrievePrincipalAccessResponse { Results = new ParameterCollection { ["AccessRights"] = rights } };
                default:
                    throw new NotSupportedException($"{request.RequestName} is not supported by the fake.");
            }
        }

        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();

        public void Delete(string entityName, Guid id) => throw new NotSupportedException();

        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();

        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
    }

    /// <summary><c>svc</c> when a user id is given, <c>sys</c> when it is null.</summary>
    public sealed class FakeOrganizationServiceFactory : IOrganizationServiceFactory
    {
        private readonly FakeDataverse _store;

        public FakeOrganizationServiceFactory(FakeDataverse store)
        {
            _store = store;
        }

        public IOrganizationService CreateOrganizationService(Guid? userId) => new RecordingOrgService(_store, elevated: userId == null);
    }

    public sealed class FakeTracingService : ITracingService
    {
        public List<string> Lines { get; } = new List<string>();

        public string Text => string.Join(Environment.NewLine, Lines);

        // Formats even without arguments, like the platform, so unescaped braces would fail here too.
        public void Trace(string format, params object[] args) => Lines.Add(string.Format(format, args ?? new object[0]));
    }

    public sealed class FakePluginContext : IPluginExecutionContext2
    {
        public Guid PortalsContactId { get; set; }
        public bool IsPortalsClientCall { get; set; }
        public Guid InitiatingUserApplicationId => Guid.Empty;
        public Guid InitiatingUserAzureActiveDirectoryObjectId => Guid.Empty;
        public Guid UserAzureActiveDirectoryObjectId => Guid.Empty;
        public int Stage { get; set; } = 30;
        public IPluginExecutionContext ParentContext { get; set; }
        public int Mode => 0;
        public int IsolationMode => 2;
        public int Depth => 1;
        public string MessageName { get; set; }
        public string PrimaryEntityName { get; set; }
        public Guid? RequestId => null;
        public string SecondaryEntityName => null;
        public ParameterCollection InputParameters { get; } = new ParameterCollection();
        public ParameterCollection OutputParameters { get; } = new ParameterCollection();
        public ParameterCollection SharedVariables { get; } = new ParameterCollection();
        public Guid UserId { get; set; }
        public Guid InitiatingUserId { get; set; }
        public Guid BusinessUnitId => Guid.Empty;
        public Guid OrganizationId => Guid.Empty;
        public string OrganizationName => "fake";
        public Guid PrimaryEntityId => Guid.Empty;
        public EntityImageCollection PreEntityImages { get; } = new EntityImageCollection();
        public EntityImageCollection PostEntityImages { get; } = new EntityImageCollection();
        public EntityReference OwningExtension => null;
        public Guid CorrelationId { get; } = Guid.NewGuid();
        public bool IsExecutingOffline => false;
        public bool IsOfflinePlayback => false;
        public bool IsInTransaction => true;
        public Guid OperationId => Guid.Empty;
        public DateTime OperationCreatedOn { get; } = DateTime.UtcNow;
    }

    /// <summary>Does nothing: stands in for platform services that PluginBase resolves but the plug-ins never use.</summary>
    internal sealed class InertProxy : RealProxy
    {
        public InertProxy(Type contract)
            : base(contract)
        {
        }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            return new ReturnMessage(null, null, 0, call.LogicalCallContext, call);
        }
    }

    public sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly FakePluginContext _context;
        private readonly FakeTracingService _tracing;
        private readonly FakeOrganizationServiceFactory _factory;

        public FakeServiceProvider(FakePluginContext context, FakeTracingService tracing, FakeOrganizationServiceFactory factory)
        {
            _context = context;
            _tracing = tracing;
            _factory = factory;
        }

        public object GetService(Type serviceType)
        {
            if (serviceType.IsInstanceOfType(_context)) return _context;
            if (serviceType.IsInstanceOfType(_tracing)) return _tracing;
            if (serviceType.IsInstanceOfType(_factory)) return _factory;
            return serviceType.IsInterface ? new InertProxy(serviceType).GetTransparentProxy() : null;
        }
    }
}
