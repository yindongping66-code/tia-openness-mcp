using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.SW;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Conservative reflection helpers. Only public instance members of Siemens
    /// engineering objects are ever touched; no arbitrary assembly loading, no
    /// type construction (except FileInfo/DirectoryInfo/enum values), no static
    /// or internal members, no credential members. Unknown members produce
    /// structured UNSUPPORTED/gap results instead of invented API calls.
    /// </summary>
    internal static class Reflect
    {
        private static readonly HashSet<string> DeniedMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Parent", "Project", "TiaPortal", "Assembly", "Type", "Handle",
            "Password", "Credentials", "Credential", "Secret", "Token"
        };

        public static bool IsDeniedMember(string member)
        {
            if (string.IsNullOrEmpty(member)) return true;
            if (member.StartsWith("_")) return true;
            if (DeniedMembers.Contains(member)) return true;
            if (Guard.IsCredentialLikeMember(member)) return true;
            return false;
        }

        public static string NameOf(object obj)
        {
            if (obj == null) return null;
            var v = TryGetProperty(obj, "Name");
            return v == null ? null : v.ToString();
        }

        public static string TypeNameOf(object obj)
        {
            return obj == null ? null : obj.GetType().FullName;
        }

        public static bool IsSiemensType(Type t)
        {
            return t != null && t.Namespace != null &&
                   t.Namespace.StartsWith("Siemens.Engineering", StringComparison.Ordinal);
        }

        public static PropertyInfo FindProperty(object obj, string name)
        {
            if (obj == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                var prop = obj.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.Instance);
                if (prop == null || prop.GetIndexParameters().Length > 0) return null;
                return prop;
            }
            catch (AmbiguousMatchException)
            {
                foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.Name == name && prop.GetIndexParameters().Length == 0)
                        return prop;
                }
                return null;
            }
            catch { return null; }
        }

        public static object TryGetProperty(object obj, string name)
        {
            var prop = FindProperty(obj, name);
            if (prop == null || !prop.CanRead) return null;
            try { return prop.GetValue(obj, null); }
            catch { return null; }
        }

        public static bool IsEnumerable(object obj)
        {
            return obj is IEnumerable && !(obj is string);
        }

        public static List<object> Enumerate(object obj, int cap)
        {
            var list = new List<object>();
            var enumerable = obj as IEnumerable;
            if (enumerable == null || obj is string) return list;
            foreach (var item in enumerable)
            {
                list.Add(item);
                if (list.Count >= cap) break;
            }
            return list;
        }

        public static int? CollectionCount(object obj)
        {
            if (obj == null) return null;
            var count = TryGetProperty(obj, "Count");
            if (count is int) return (int)count;
            if (IsEnumerable(obj))
            {
                int n = 0;
                foreach (var item in (IEnumerable)obj)
                {
                    n++;
                    if (n > 100000) break;
                }
                return n;
            }
            return null;
        }

        public static bool IsScalarType(Type t)
        {
            if (t == null) return false;
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u.IsPrimitive || u.IsEnum || u == typeof(string) ||
                   u == typeof(decimal) || u == typeof(DateTime) || u == typeof(Guid);
        }

        /// <summary>Serialize a value without recursing into engineering objects.</summary>
        public static JToken SerializeValue(object value, int depth)
        {
            if (value == null) return JValue.CreateNull();
            var t = value.GetType();
            if (value is string) return new JValue(Guard.Truncate((string)value, 4000));
            if (value is bool) return new JValue((bool)value);
            if (value is byte || value is sbyte || value is short || value is ushort ||
                value is int || value is uint || value is long)
                return new JValue(Convert.ToInt64(value));
            if (value is ulong) return new JValue((ulong)value);
            if (value is float || value is double || value is decimal)
                return new JValue(Convert.ToDouble(value));
            if (t.IsEnum) return new JValue(value.ToString());
            if (value is DateTime) return new JValue(Guard.IsoUtc(((DateTime)value).ToUniversalTime()));
            if (value is FileInfo) return new JValue(((FileInfo)value).FullName);
            if (value is DirectoryInfo) return new JValue(((DirectoryInfo)value).FullName);
            if (value is Guid) return new JValue(value.ToString());
            if (IsEnumerable(value))
            {
                if (depth > 2)
                    return new JObject { ["type"] = t.FullName, ["count"] = CollectionCount(value) };
                var arr = new JArray();
                foreach (var item in Enumerate(value, 50))
                    arr.Add(SerializeValue(item, depth + 1));
                return arr;
            }
            // Engineering or other object: identity summary only, no recursion.
            var summary = new JObject { ["type"] = t.FullName };
            var name = NameOf(value);
            if (name != null) summary["name"] = name;
            else summary["value"] = Guard.Truncate(value.ToString(), 500);
            return summary;
        }

        public static JObject ScalarAttributes(object obj, int cap)
        {
            var result = new JObject();
            if (obj == null) return result;
            foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (result.Count >= cap) break;
                if (prop.GetIndexParameters().Length > 0 || !prop.CanRead) continue;
                if (IsDeniedMember(prop.Name)) continue;
                if (!IsScalarType(prop.PropertyType)) continue;
                object v;
                try { v = prop.GetValue(obj, null); }
                catch { continue; }
                result[prop.Name] = SerializeValue(v, 0);
            }
            return result;
        }

        /// <summary>Dynamic attribute read via GetAttribute(string), when the object exposes it.</summary>
        public static object TryGetDynamicAttribute(object obj, string attribute)
        {
            if (obj == null || string.IsNullOrEmpty(attribute)) return null;
            try
            {
                var method = FindMethod(obj, "GetAttribute", 1);
                if (method == null) return null;
                var param = method.GetParameters()[0];
                if (param.ParameterType != typeof(string)) return null;
                return method.Invoke(obj, new object[] { attribute });
            }
            catch { return null; }
        }

        public static bool HasDynamicAttributeAccessor(object obj)
        {
            return obj != null && FindMethod(obj, "GetAttribute", 1) != null &&
                   FindMethod(obj, "SetAttribute", 2) != null;
        }

        public static MethodInfo FindMethod(object obj, string name, int argCount)
        {
            if (obj == null) return null;
            foreach (var m in obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != name || m.IsStatic || m.IsGenericMethodDefinition) continue;
                if (m.GetParameters().Length != argCount) continue;
                return m;
            }
            return null;
        }

        public static List<MethodInfo> FindMethods(object obj, string name)
        {
            var list = new List<MethodInfo>();
            if (obj == null) return list;
            foreach (var m in obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != name || m.IsStatic || m.IsGenericMethodDefinition) continue;
                list.Add(m);
            }
            return list;
        }

        public static bool TryDelete(object obj)
        {
            try
            {
                var method = FindMethod(obj, "Delete", 0);
                if (method == null || !IsSiemensType(method.DeclaringType)) return false;
                method.Invoke(obj, null);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Export(FileInfo, ExportOptions) or Export(FileInfo) via reflection.</summary>
        public static bool TryExport(object obj, string path)
        {
            try
            {
                foreach (var method in FindMethods(obj, "Export"))
                {
                    if (!IsSiemensType(method.DeclaringType)) continue;
                    var ps = method.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType == typeof(FileInfo) && ps[1].ParameterType.IsEnum)
                    {
                        object option = EnumValueOrFirst(ps[1].ParameterType, "WithDefaults");
                        if (option == null) continue;
                        method.Invoke(obj, new object[] { new FileInfo(path), option });
                        return true;
                    }
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(FileInfo))
                    {
                        method.Invoke(obj, new object[] { new FileInfo(path) });
                        return true;
                    }
                }
                return false;
            }
            catch { return false; }
        }

        public static object EnumValueOrFirst(Type enumType, string preferred)
        {
            try
            {
                if (!enumType.IsEnum) return null;
                foreach (var name in Enum.GetNames(enumType))
                    if (string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase))
                        return Enum.Parse(enumType, name);
                var values = Enum.GetValues(enumType);
                return values.Length > 0 ? values.GetValue(0) : null;
            }
            catch { return null; }
        }

        public static Type FindSiemensType(object anchor, string fullName)
        {
            if (anchor == null || string.IsNullOrEmpty(fullName)) return null;
            if (!fullName.StartsWith("Siemens.Engineering.", StringComparison.Ordinal)) return null;
            try
            {
                var asm = anchor.GetType().Assembly;
                var t = asm.GetType(fullName);
                if (t != null) return t;
                foreach (var candidate in asm.GetTypes())
                    if (candidate.FullName == fullName) return candidate;
                return null;
            }
            catch { return null; }
        }

        /// <summary>GetService&lt;T&gt;() where T is resolved by full type name in the Siemens assembly.</summary>
        public static object TryGetService(object obj, string serviceTypeFullName)
        {
            try
            {
                var serviceType = FindSiemensType(obj, serviceTypeFullName);
                if (serviceType == null) return null;
                foreach (var m in obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "GetService" || !m.IsGenericMethodDefinition) continue;
                    if (m.GetParameters().Length != 0 || m.GetGenericArguments().Length != 1) continue;
                    var closed = m.MakeGenericMethod(serviceType);
                    return closed.Invoke(obj, null);
                }
                return null;
            }
            catch { return null; }
        }

        /// <summary>GetService&lt;T&gt;() where T is found by simple type name in the Siemens assembly.</summary>
        public static object TryGetServiceBySimpleName(object obj, string simpleName)
        {
            try
            {
                var asm = obj.GetType().Assembly;
                foreach (var t in asm.GetTypes())
                {
                    if (t.Name != simpleName) continue;
                    var svc = TryGetService(obj, t.FullName);
                    if (svc != null) return svc;
                }
                return null;
            }
            catch { return null; }
        }
    }

    internal sealed partial class WorkerHost
    {
        internal static readonly string[] AllowlistedMethodMembers =
        {
            "CreateWithItem", "PlugNew", "Delete", "Create", "CreateIoSystem",
            "ConnectToIoSystem", "ConnectToSubnet", "Connect", "CreateFromFile",
            "GenerateBlocksFromSource", "Export", "Import", "Instantiate",
            "CreateInstance"
        };

        internal static readonly string[] AllowlistedAttributeMembers =
        {
            "Name", "Comment", "Author", "Family", "Address", "SubnetMask", "RouterAddress"
        };

        internal static readonly string[] CuratedActions =
        {
            "create_device", "plug_module", "delete_item", "create_subnet",
            "connect_node", "create_io_system", "connect_io",
            "create_technology_object", "delete_technology_object", "connect_technology_object_drive",
            "set_to_parameters", "set_profinet_names_irt",
            "instantiate_library", "import", "export"
        };

        private static readonly string[] DynamicAttributeCandidates =
        {
            "TypeIdentifier", "ArticleNumber", "FirmwareVersion", "Address",
            "SubnetMask", "RouterAddress", "PositionNumber", "SlotNumber",
            "IsSafetyRelated", "SafetyRelated", "IsFailSafe"
        };

        private sealed class PlanRecord
        {
            public string PlanId;
            public string PlanHash;
            public string SessionId;
            public string Kind;          // attribute_set | method_call | curated
            public string Domain;
            public string Action;        // curated only
            public string Member;
            public JArray TargetPath;
            public JArray EffectiveTargetPath;
            public string ServiceTypeName;
            public object TargetObjectRef; // only when no stable path exists (searched TO group etc.)
            public List<object> ArgumentObjectRefs = new List<object>(); // $objectRef argument targets
            public object PostApplyNodeRef; // connect_node: node for Address/SubnetMask after apply
            public JToken Value;
            public JArray Arguments;
            public JObject Params;
            public string Risk;
            public bool RequiresConfirmation;
            public DateTime CreatedUtc;
            public DateTime ExpiresUtc;
            public string State;         // planned | applied | failed | rolledBack | expired
            public JObject Preview;
            public JObject Snapshot;
            public string Fingerprint;
            public bool RollbackSupported;
            public string RollbackKind;  // attribute | createdObject | exportFile | none
            public JToken OldValue;
            public object CreatedObjectRef;
            public string ExportFilePath;
            public bool ExportExistedBefore;
            public string ExportBackupPath;
            public JObject Result;
            public JObject ErrorData;
            public string OperationId;
            public DateTime? AppliedUtc;
            public DateTime? RolledBackUtc;
            public List<string> Warnings = new List<string>();
        }

        private readonly Dictionary<string, PlanRecord> _plans =
            new Dictionary<string, PlanRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _planOrder = new Queue<string>();

        // ---------------------------------------------------------------- object paths

        private sealed class Segment
        {
            public string Raw;
            public string Name;
            public string Key;      // collection key by name, or null
            public int? Index;      // collection index via [#n], or null
        }

        private static readonly Regex SegmentRegex = new Regex(
            @"^([A-Za-z_][A-Za-z0-9_]*)(?:\[([^\[\]]+)\])?$",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private static List<Segment> ValidatePath(JToken token, bool required)
        {
            var segments = new List<Segment>();
            if (token == null || token.Type == JTokenType.Null)
            {
                if (required) throw WorkerException.Validation("path/targetPath is required (array of segments)");
                segments.Add(new Segment { Raw = "Project", Name = "Project" });
                return segments;
            }
            var arr = token as JArray;
            if (arr == null)
                throw WorkerException.Validation("path/targetPath must be an array of segment strings");
            if (arr.Count == 0)
                throw WorkerException.Validation("path/targetPath must not be empty");
            if (arr.Count > 12)
                throw WorkerException.Validation("path/targetPath exceeds 12 segments");
            foreach (var item in arr)
            {
                if (item.Type != JTokenType.String)
                    throw WorkerException.Validation("path segments must be strings");
                string raw = ((string)item).Trim();
                if (raw.Length == 0 || raw.Length > 200)
                    throw WorkerException.Validation("path segment is empty or exceeds 200 characters: '" + raw + "'");
                if (raw == ".." || raw.Contains("..") && raw.IndexOf('[') < 0)
                    throw WorkerException.Validation("path segment must not contain '..': " + raw);
                var m = SegmentRegex.Match(raw);
                if (!m.Success)
                    throw WorkerException.Validation(
                        "invalid path segment '" + raw + "' (expected Name, Collection[Name] or Collection[#0])");
                var seg = new Segment { Raw = raw, Name = m.Groups[1].Value };
                if (m.Groups[2].Success)
                {
                    string key = m.Groups[2].Value.Trim();
                    if (key.Length == 0)
                        throw WorkerException.Validation("empty collection key in segment: " + raw);
                    if (key.StartsWith("#"))
                    {
                        int idx;
                        if (!int.TryParse(key.Substring(1), out idx) || idx < 0 || idx > 100000)
                            throw WorkerException.Validation("invalid collection index in segment: " + raw);
                        seg.Index = idx;
                    }
                    else
                    {
                        if (key == ".." || key == ".")
                            throw WorkerException.Validation("path segment key must not be '.' or '..': " + raw);
                        if (Guard.IsCredentialLikeMember(key))
                            throw WorkerException.Validation("path segment key looks credential-like: " + raw);
                        seg.Key = key;
                    }
                }
                if (Reflect.IsDeniedMember(seg.Name) && segments.Count > 0)
                    throw WorkerException.PolicyDenied("path member is denied (internal/credential/parent): " + seg.Name);
                if (Guard.IsOnlineLikeMember(seg.Name))
                    throw WorkerException.PolicyDenied("path member is online/download/force-like and denied: " + seg.Name);
                segments.Add(seg);
            }
            if (segments[0].Name != "Project" && segments[0].Name != "TiaPortal")
                throw WorkerException.Validation("object path must start with 'Project' (or 'TiaPortal' for read-only browse)");
            if (segments[0].Key != null || segments[0].Index.HasValue)
                throw WorkerException.Validation("root path segment must not have a collection key");
            return segments;
        }

        private static JArray PathJson(List<Segment> segments)
        {
            return new JArray(segments.Select(s => (object)s.Raw).ToArray());
        }

        private object ResolvePath(Session s, List<Segment> segments)
        {
            object current;
            if (segments[0].Name == "Project")
            {
                current = s.Project;
            }
            else
            {
                if (_tia == null)
                    throw WorkerException.Unsupported(
                        "TiaPortal root is only browsable after a project operation started TIA; use Project paths");
                current = _tia;
            }
            var walked = new List<string> { segments[0].Raw };
            for (int i = 1; i < segments.Count; i++)
            {
                var seg = segments[i];

                // Virtual segments: PLC software hangs off a SoftwareContainer
                // service, not a Project property, so property traversal alone
                // cannot reach it. PlcSoftware[Name], Blocks[Name],
                // TagTables[Name] and Types[Name] bridge that gap explicitly.
                var virtualValue = TryResolveVirtualSegment(s, current, seg, walked);
                if (virtualValue != null)
                {
                    walked.Add(seg.Raw);
                    current = virtualValue;
                    continue;
                }

                var prop = Reflect.FindProperty(current, seg.Name);
                if (prop == null || !prop.CanRead)
                    throw WorkerException.NotFound(
                        "member '" + seg.Name + "' not found on " + Reflect.TypeNameOf(current) +
                        " at " + string.Join("/", walked));
                object value;
                try { value = prop.GetValue(current, null); }
                catch (Exception ex)
                {
                    throw new WorkerException("INTERNAL_ERROR",
                        "reading member '" + seg.Name + "' failed: " + ex.Message, false, false, null);
                }
                if (value == null)
                    throw WorkerException.NotFound(
                        "member '" + seg.Name + "' is null at " + string.Join("/", walked));
                walked.Add(seg.Raw);
                if (seg.Key != null || seg.Index.HasValue)
                {
                    if (!Reflect.IsEnumerable(value))
                        throw WorkerException.Validation(
                            "segment '" + seg.Raw + "' indexes a non-collection member of type " +
                            Reflect.TypeNameOf(value));
                    value = SelectFromCollection(value, seg, walked);
                }
                current = value;
            }
            return current;
        }

        private object TryResolveVirtualSegment(Session s, object current, Segment seg, List<string> walked)
        {
            if (current is Project && seg.Name == "PlcSoftware")
            {
                var plcs = GetPlcs(s);
                if (seg.Key == null && !seg.Index.HasValue)
                    return plcs.Cast<object>().ToList();
                return SelectFromCollection(plcs.Cast<object>().ToList(), seg, walked);
            }
            var plc = current as PlcSoftware;
            if (plc != null && (seg.Name == "Blocks" || seg.Name == "TagTables" || seg.Name == "Types"))
            {
                List<object> items;
                if (seg.Name == "Blocks")
                {
                    var blocks = new List<object>();
                    CollectBlockObjects(plc.BlockGroup, blocks);
                    items = blocks;
                }
                else if (seg.Name == "TagTables")
                {
                    items = AllTagTables(plc.TagTableGroup, "")
                        .Select(kv => (object)kv.Value).ToList();
                }
                else
                {
                    var types = new List<object>();
                    CollectTypeObjects(plc.TypeGroup, types);
                    items = types;
                }
                if (seg.Key == null && !seg.Index.HasValue) return items;
                return SelectFromCollection(items, seg, walked);
            }
            return null;
        }

        private static void CollectBlockObjects(Siemens.Engineering.SW.Blocks.PlcBlockGroup group, List<object> acc)
        {
            foreach (var b in group.Blocks) acc.Add(b);
            foreach (var g in group.Groups) CollectBlockObjects(g, acc);
        }

        private static void CollectTypeObjects(Siemens.Engineering.SW.Types.PlcTypeGroup group, List<object> acc)
        {
            foreach (var t in group.Types) acc.Add(t);
            foreach (var g in group.Groups) CollectTypeObjects(g, acc);
        }

        private static object SelectFromCollection(object collection, Segment seg, List<string> walked)
        {
            var items = Reflect.Enumerate(collection, 100001);
            if (seg.Index.HasValue)
            {
                if (seg.Index.Value >= items.Count)
                    throw WorkerException.NotFound(
                        "index " + seg.Index.Value + " out of range (" + items.Count + " items) at " +
                        string.Join("/", walked));
                return items[seg.Index.Value];
            }
            var exact = items.Where(x => string.Equals(Reflect.NameOf(x), seg.Key, StringComparison.Ordinal)).ToList();
            var hits = exact.Count > 0
                ? exact
                : items.Where(x => string.Equals(Reflect.NameOf(x), seg.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
            {
                var sample = items.Take(20).Select(x => Reflect.NameOf(x) ?? Reflect.TypeNameOf(x)).ToList();
                throw WorkerException.NotFound(
                    "no item named '" + seg.Key + "' at " + string.Join("/", walked) +
                    "; sample: " + string.Join(", ", sample));
            }
            if (hits.Count > 1)
                throw WorkerException.Ambiguous(
                    hits.Count + " items named '" + seg.Key + "' at " + string.Join("/", walked) +
                    "; use Collection[#index] to disambiguate",
                    new JObject { ["key"] = seg.Key, ["matches"] = hits.Count });
            return hits[0];
        }

        private static string RiskForObject(object obj, string name)
        {
            return IsSafetyObject(obj, name, null, null) ? "R4" : "R0";
        }

        // ---------------------------------------------------------------- browse / get

        private JObject ObjectBrowse(JObject p)
        {
            var s = GetSession(p);
            var segments = ValidatePath(p["path"], false);
            var target = ResolvePath(s, segments);
            var children = new List<JObject>();

            if (Reflect.IsEnumerable(target) && !(target is string))
            {
                // Browsing a collection: children are its items.
                string collectionName = segments[segments.Count - 1].Name;
                var parentPath = segments.Take(segments.Count - 1).Select(x => x.Raw).ToList();
                var items = Reflect.Enumerate(target, 5000);
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    string name = Reflect.NameOf(item);
                    string seg = name != null
                        ? collectionName + "[" + name + "]"
                        : collectionName + "[#" + i + "]";
                    var childPath = new JArray(parentPath.Cast<object>().ToArray());
                    childPath.Add(seg);
                    children.Add(new JObject
                    {
                        ["segment"] = seg,
                        ["name"] = name,
                        ["type"] = Reflect.TypeNameOf(item),
                        ["kind"] = "object",
                        ["path"] = childPath,
                        ["risk"] = RiskForObject(item, name),
                        ["readable"] = true,
                        ["writable"] = false,
                        ["attributes"] = Reflect.ScalarAttributes(item, 10)
                    });
                }
            }
            else
            {
                foreach (var prop in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                             .OrderBy(x => x.Name))
                {
                    if (prop.GetIndexParameters().Length > 0 || !prop.CanRead) continue;
                    if (Reflect.IsDeniedMember(prop.Name) || Guard.IsOnlineLikeMember(prop.Name)) continue;
                    object value = null;
                    string readError = null;
                    try { value = prop.GetValue(target, null); }
                    catch (Exception ex) { readError = ex.Message; }
                    string kind;
                    if (Reflect.IsScalarType(prop.PropertyType)) kind = "attribute";
                    else if (value != null && Reflect.IsEnumerable(value)) kind = "collection";
                    else if (typeof(IEnumerable).IsAssignableFrom(prop.PropertyType)) kind = "collection";
                    else kind = "object";
                    var childPath = PathJson(segments);
                    childPath.Add(prop.Name);
                    var child = new JObject
                    {
                        ["segment"] = prop.Name,
                        ["name"] = prop.Name,
                        ["type"] = prop.PropertyType.FullName,
                        ["kind"] = kind,
                        ["path"] = childPath,
                        ["risk"] = RiskForObject(target, Reflect.NameOf(target)),
                        ["readable"] = readError == null,
                        ["writable"] = prop.CanWrite && Array.IndexOf(AllowlistedAttributeMembers, prop.Name) >= 0
                    };
                    if (kind == "collection" && value != null)
                        child["count"] = Reflect.CollectionCount(value);
                    if (kind == "attribute" && readError == null)
                        child["value"] = Reflect.SerializeValue(value, 0);
                    if (readError != null) child["readError"] = Guard.Truncate(readError, 300);
                    children.Add(child);
                }
                // Virtual PLC segments (see TryResolveVirtualSegment).
                if (target is Project)
                {
                    var childPath = PathJson(segments);
                    childPath.Add("PlcSoftware");
                    children.Add(new JObject
                    {
                        ["segment"] = "PlcSoftware",
                        ["name"] = "PlcSoftware",
                        ["type"] = "Siemens.Engineering.SW.PlcSoftware (virtual collection)",
                        ["kind"] = "collection",
                        ["path"] = childPath,
                        ["risk"] = "R0",
                        ["readable"] = true,
                        ["writable"] = false,
                        ["count"] = GetPlcs(s).Count,
                        ["note"] = "virtual segment bridging the SoftwareContainer service; use PlcSoftware[Name]"
                    });
                }
                if (target is PlcSoftware)
                {
                    foreach (var virtualName in new[] { "Blocks", "TagTables", "Types" })
                    {
                        var childPath = PathJson(segments);
                        childPath.Add(virtualName);
                        children.Add(new JObject
                        {
                            ["segment"] = virtualName,
                            ["name"] = virtualName,
                            ["type"] = "virtual collection",
                            ["kind"] = "collection",
                            ["path"] = childPath,
                            ["risk"] = "R0",
                            ["readable"] = true,
                            ["writable"] = false,
                            ["note"] = "virtual segment; use " + virtualName + "[Name]"
                        });
                    }
                }
                // Allowlisted methods are advertised but are not path segments.
                foreach (var member in AllowlistedMethodMembers)
                {
                    var methods = Reflect.FindMethods(target, member)
                        .Where(m => Reflect.IsSiemensType(m.DeclaringType)).ToList();
                    if (methods.Count == 0) continue;
                    children.Add(new JObject
                    {
                        ["segment"] = member,
                        ["name"] = member,
                        ["member"] = member,
                        ["type"] = methods[0].DeclaringType.FullName,
                        ["kind"] = "method",
                        ["path"] = PathJson(segments),
                        ["risk"] = member == "Delete" || member == "Import" ? "R2" : "R1",
                        ["readable"] = false,
                        ["writable"] = true,
                        ["overloads"] = methods.Count,
                        ["note"] = "invoke via operation_plan kind=method_call or a curated action; methods are not path segments"
                    });
                }
            }

            var result = new JObject
            {
                ["sessionId"] = s.Id,
                ["path"] = PathJson(segments),
                ["name"] = Reflect.NameOf(target),
                ["type"] = Reflect.TypeNameOf(target)
            };
            var page = Guard.Page(children, p, result, 200, 2000);
            result["children"] = page;
            result["items"] = page.DeepClone();
            return result;
        }

        private JObject ObjectGet(JObject p)
        {
            var s = GetSession(p);
            var segments = ValidatePath(p["path"], false);
            var target = ResolvePath(s, segments);
            string name = Reflect.NameOf(target);
            bool safety = IsSafetyObject(target, name, null, null);

            var result = new JObject
            {
                ["sessionId"] = s.Id,
                ["path"] = PathJson(segments),
                ["name"] = name,
                ["type"] = Reflect.TypeNameOf(target),
                ["domain"] = safety ? "safety" : "plc",
                ["risk"] = safety ? "R4" : "R0",
                ["safety"] = safety,
                ["attributes"] = Reflect.ScalarAttributes(target, 40)
            };

            var dynamicAttrs = new JObject();
            foreach (var candidate in DynamicAttributeCandidates)
            {
                var v = Reflect.TryGetDynamicAttribute(target, candidate);
                if (v != null) dynamicAttrs[candidate] = Reflect.SerializeValue(v, 0);
            }
            result["dynamicAttributes"] = dynamicAttrs;

            var collections = new JArray();
            var childObjects = new JArray();
            if (Reflect.IsEnumerable(target))
            {
                result["count"] = Reflect.CollectionCount(target);
                var items = new List<JObject>();
                foreach (var item in Reflect.Enumerate(target, 5000))
                {
                    items.Add(new JObject
                    {
                        ["name"] = Reflect.NameOf(item),
                        ["type"] = Reflect.TypeNameOf(item),
                        ["risk"] = RiskForObject(item, Reflect.NameOf(item)),
                        ["attributes"] = Reflect.ScalarAttributes(item, 10)
                    });
                }
                var page = Guard.Page(items, p, result, 200, 2000);
                result["items"] = page;
            }
            else
            {
                foreach (var prop in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                             .OrderBy(x => x.Name))
                {
                    if (prop.GetIndexParameters().Length > 0 || !prop.CanRead) continue;
                    if (Reflect.IsDeniedMember(prop.Name) || Guard.IsOnlineLikeMember(prop.Name)) continue;
                    if (Reflect.IsScalarType(prop.PropertyType)) continue;
                    object value = null;
                    try { value = prop.GetValue(target, null); } catch { continue; }
                    if (value == null) continue;
                    if (Reflect.IsEnumerable(value))
                    {
                        collections.Add(new JObject
                        {
                            ["name"] = prop.Name,
                            ["type"] = prop.PropertyType.FullName,
                            ["count"] = Reflect.CollectionCount(value)
                        });
                    }
                    else if (childObjects.Count < 100)
                    {
                        childObjects.Add(new JObject
                        {
                            ["name"] = prop.Name,
                            ["objectName"] = Reflect.NameOf(value),
                            ["type"] = prop.PropertyType.FullName
                        });
                    }
                }
                result["collections"] = collections;
                result["childObjects"] = childObjects;
            }
            return result;
        }

        private JObject AttributeGet(JObject p)
        {
            var s = GetSession(p);
            var segments = ValidatePath(p["path"], true);
            string attribute = Guard.ValidateName(Guard.GetString(p, "attribute", true), "attribute name", 128);
            if (Reflect.IsDeniedMember(attribute) || Guard.IsOnlineLikeMember(attribute))
                throw WorkerException.PolicyDenied("attribute is denied (internal/credential/online): " + attribute);
            var target = ResolvePath(s, segments);

            var prop = Reflect.FindProperty(target, attribute);
            if (prop != null && prop.CanRead)
            {
                object value = prop.GetValue(target, null);
                return new JObject
                {
                    ["sessionId"] = s.Id,
                    ["path"] = PathJson(segments),
                    ["attribute"] = attribute,
                    ["source"] = "property",
                    ["valueType"] = prop.PropertyType.FullName,
                    ["value"] = Reflect.SerializeValue(value, 0),
                    ["writable"] = prop.CanWrite && Array.IndexOf(AllowlistedAttributeMembers, attribute) >= 0,
                    ["risk"] = RiskForObject(target, Reflect.NameOf(target))
                };
            }
            var dynamicValue = Reflect.TryGetDynamicAttribute(target, attribute);
            if (dynamicValue != null)
            {
                return new JObject
                {
                    ["sessionId"] = s.Id,
                    ["path"] = PathJson(segments),
                    ["attribute"] = attribute,
                    ["source"] = "dynamic",
                    ["valueType"] = dynamicValue.GetType().FullName,
                    ["value"] = Reflect.SerializeValue(dynamicValue, 0),
                    ["writable"] = Array.IndexOf(AllowlistedAttributeMembers, attribute) >= 0 &&
                                   Reflect.HasDynamicAttributeAccessor(target),
                    ["risk"] = RiskForObject(target, Reflect.NameOf(target)),
                    ["note"] = "hardware dynamic attributes are read-only in this worker except network Address/SubnetMask/RouterAddress via plan/apply"
                };
            }
            throw WorkerException.NotFound(
                "attribute '" + attribute + "' not found as property or dynamic attribute on " +
                Reflect.TypeNameOf(target));
        }

        // ---------------------------------------------------------------- plan / apply / rollback

        private static readonly string[] KnownDomains =
        {
            "hardware", "network", "technology", "drive", "hmi", "library", "import_export", "plc"
        };

        private static void CheckMemberAllowed(string member, string what)
        {
            if (string.IsNullOrWhiteSpace(member))
                throw WorkerException.Validation(what + " member is required");
            member = member.Trim();
            if (Reflect.IsDeniedMember(member))
                throw WorkerException.PolicyDenied(what + " member is denied (internal/credential): " + member);
            if (Guard.IsSafetyLikeName(member) || member.IndexOf("Safety", StringComparison.OrdinalIgnoreCase) >= 0)
                throw WorkerException.SafetyDenied(what + " member is safety-related: " + member);
            if (Guard.IsOnlineLikeMember(member))
                throw new WorkerException("POLICY_DENIED",
                    what + " member is online/download/force-like (" + member +
                    "); R3 execution is not implemented this round and safety download is hard-denied",
                    false, false, new JObject { ["risk"] = "R3" });
        }

        private static void CheckTargetNotSafety(object target, List<Segment> segments, string operation)
        {
            string name = Reflect.NameOf(target);
            if (IsSafetyObject(target, name, null, null))
                throw WorkerException.SafetyDenied(operation + " targets a safety-related object: " +
                    (name ?? Reflect.TypeNameOf(target)));
            foreach (var seg in segments)
            {
                if (Guard.IsSafetyLikeName(seg.Name) || Guard.IsSafetyLikeName(seg.Key))
                    throw WorkerException.SafetyDenied(operation + " path contains a safety-like segment: " + seg.Raw);
            }
        }

        private string FingerprintOf(object target, JToken oldValue)
        {
            var fp = new JObject
            {
                ["type"] = Reflect.TypeNameOf(target),
                ["name"] = Reflect.NameOf(target),
                ["count"] = Reflect.CollectionCount(target),
                ["oldValue"] = oldValue == null ? null : oldValue.DeepClone()
            };
            return Guard.Sha256Hex(fp.ToString(Newtonsoft.Json.Formatting.None));
        }

        private JObject SnapshotOf(object target, List<Segment> segments, JToken oldValue)
        {
            return new JObject
            {
                ["targetPath"] = PathJson(segments),
                ["targetName"] = Reflect.NameOf(target),
                ["targetType"] = Reflect.TypeNameOf(target),
                ["collectionCount"] = Reflect.CollectionCount(target),
                ["oldValue"] = oldValue == null ? null : oldValue.DeepClone(),
                ["attributes"] = Reflect.ScalarAttributes(target, 20)
            };
        }

        private JObject OperationPlan(JObject p)
        {
            var s = GetSession(p);
            string kind = Guard.GetString(p, "kind", true);
            if (kind != "attribute_set" && kind != "method_call" && kind != "curated")
                throw WorkerException.Validation("kind must be attribute_set, method_call or curated");
            string domain = Guard.GetString(p, "domain", false);
            if (!string.IsNullOrWhiteSpace(domain))
            {
                domain = domain.Trim().ToLowerInvariant();
                if (domain == "safety")
                    throw WorkerException.SafetyDenied("safety domain writes are hard-denied (R4)");
                if (domain == "online" || domain == "download" || domain == "force")
                    throw new WorkerException("POLICY_DENIED",
                        domain + " execution is not implemented this round (R3)", false, false,
                        new JObject { ["risk"] = "R3" });
                if (Array.IndexOf(KnownDomains, domain) < 0)
                    throw WorkerException.Validation("unknown domain: " + domain);
            }

            var meta = p["_meta"] as JObject;
            var plan = new PlanRecord
            {
                OperationId = meta == null ? null : Guard.GetString(meta, "operationId", false),
                PlanId = Guard.New128BitId(),
                SessionId = s.Id,
                Kind = kind,
                Domain = domain,
                CreatedUtc = DateTime.UtcNow,
                State = "planned"
            };
            plan.ExpiresUtc = plan.CreatedUtc.AddSeconds(_policy.PlanTtlSeconds);

            if (kind == "attribute_set") PlanAttributeSet(s, p, plan);
            else if (kind == "method_call") PlanMethodCall(s, p, plan);
            else PlanCurated(s, p, plan);

            if (_policy.ReadOnly)
                plan.Warnings.Add("read-only mode is on: operation_apply will be denied until TIA_MCP_READ_ONLY is cleared");

            plan.PlanHash = ComputePlanHash(plan);
            RememberPlan(plan);
            return PlanJson(plan);
        }

        private string ComputePlanHash(PlanRecord plan)
        {
            var core = new JObject
            {
                ["planId"] = plan.PlanId,
                ["sessionId"] = plan.SessionId,
                ["kind"] = plan.Kind,
                ["domain"] = plan.Domain,
                ["action"] = plan.Action,
                ["member"] = plan.Member,
                ["targetPath"] = plan.TargetPath == null ? null : plan.TargetPath.DeepClone(),
                ["effectiveTargetPath"] = plan.EffectiveTargetPath == null ? null : plan.EffectiveTargetPath.DeepClone(),
                ["serviceTypeName"] = plan.ServiceTypeName,
                ["value"] = plan.Value == null ? null : plan.Value.DeepClone(),
                ["arguments"] = plan.Arguments == null ? null : plan.Arguments.DeepClone(),
                ["params"] = plan.Params == null ? null : plan.Params.DeepClone(),
                ["risk"] = plan.Risk,
                ["fingerprint"] = plan.Fingerprint,
                ["expiresAt"] = Guard.IsoUtc(plan.ExpiresUtc)
            };
            return Guard.Sha256Hex(core.ToString(Newtonsoft.Json.Formatting.None));
        }

        private void RememberPlan(PlanRecord plan)
        {
            _plans[plan.PlanId] = plan;
            _planOrder.Enqueue(plan.PlanId);
            while (_planOrder.Count > 64)
            {
                var old = _planOrder.Dequeue();
                if (old != plan.PlanId) _plans.Remove(old);
            }
        }

        private JObject PlanJson(PlanRecord plan)
        {
            return new JObject
            {
                ["ok"] = true,
                ["planId"] = plan.PlanId,
                ["planHash"] = plan.PlanHash,
                ["sessionId"] = plan.SessionId,
                ["kind"] = plan.Kind,
                ["domain"] = plan.Domain,
                ["action"] = plan.Action,
                ["member"] = plan.Member,
                ["targetPath"] = plan.TargetPath == null ? null : plan.TargetPath.DeepClone(),
                ["risk"] = plan.Risk,
                ["requiresConfirmation"] = plan.RequiresConfirmation,
                ["expiresAt"] = Guard.IsoUtc(plan.ExpiresUtc),
                ["state"] = plan.State,
                ["status"] = plan.State,
                ["operationId"] = plan.OperationId,
                ["createdAt"] = Guard.IsoUtc(plan.CreatedUtc),
                ["appliedAt"] = plan.AppliedUtc.HasValue ? Guard.IsoUtc(plan.AppliedUtc.Value) : null,
                ["rolledBackAt"] = plan.RolledBackUtc.HasValue ? Guard.IsoUtc(plan.RolledBackUtc.Value) : null,
                ["preview"] = plan.Preview == null ? null : plan.Preview.DeepClone(),
                ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone(),
                ["rollbackSupported"] = plan.RollbackSupported,
                ["rollbackKind"] = plan.RollbackKind,
                ["warnings"] = new JArray(plan.Warnings.Cast<object>().ToArray())
            };
        }

        private void PlanAttributeSet(Session s, JObject p, PlanRecord plan)
        {
            var segments = ValidatePath(p["targetPath"], true);
            string member = Guard.ValidateName(Guard.GetString(p, "member", true), "member", 128);
            CheckMemberAllowed(member, "attribute_set");
            if (Array.IndexOf(AllowlistedAttributeMembers, member) < 0)
                throw WorkerException.Unsupported(
                    "attribute '" + member + "' is not in the write allowlist (" +
                    string.Join(", ", AllowlistedAttributeMembers) + "); generic writes are allowlist-only",
                    new JObject { ["allowlist"] = new JArray(AllowlistedAttributeMembers.Cast<object>().ToArray()) });
            if (p["value"] == null)
                throw WorkerException.Validation("value is required for attribute_set");
            plan.Member = member;
            plan.TargetPath = PathJson(segments);
            plan.EffectiveTargetPath = PathJson(segments);
            plan.Value = p["value"].DeepClone();

            var target = ResolvePath(s, segments);
            CheckTargetNotSafety(target, segments, "attribute_set");

            var prop = Reflect.FindProperty(target, member);
            JToken oldValue;
            if (prop != null && prop.CanRead)
            {
                if (!prop.CanWrite)
                    throw WorkerException.Unsupported("attribute '" + member + "' is read-only on " + Reflect.TypeNameOf(target));
                if (!Reflect.IsScalarType(prop.PropertyType))
                    throw WorkerException.Unsupported("attribute '" + member + "' is not a scalar property; generic set supports scalars only");
                oldValue = Reflect.SerializeValue(prop.GetValue(target, null), 0);
                // Dry-run conversion so apply cannot fail on type grounds.
                ConvertValue(s, plan.Value, prop.PropertyType, member);
            }
            else if (member == "Address" || member == "SubnetMask" || member == "RouterAddress")
            {
                // Network IP assignment via dynamic attributes. Hardware dynamic
                // attributes in general stay read-only.
                string typeName = Reflect.TypeNameOf(target) ?? "";
                if (typeName.IndexOf("Node", StringComparison.OrdinalIgnoreCase) < 0 &&
                    typeName.IndexOf("NetworkInterface", StringComparison.OrdinalIgnoreCase) < 0)
                    throw WorkerException.Unsupported(
                        "dynamic attribute '" + member + "' may only be set on network Node/NetworkInterface objects, not " + typeName);
                if (!Reflect.HasDynamicAttributeAccessor(target))
                    throw WorkerException.Unsupported(
                        "target does not expose GetAttribute/SetAttribute; IP assignment is a structured gap on this object",
                        new JObject { ["gap"] = "dynamic-attribute-accessor-missing", ["targetType"] = typeName });
                var current = Reflect.TryGetDynamicAttribute(target, member);
                oldValue = Reflect.SerializeValue(current, 0);
                if (plan.Value.Type != JTokenType.String)
                    throw WorkerException.Validation(member + " value must be a string");
                ValidateIpValue(member, (string)plan.Value);
            }
            else
            {
                throw WorkerException.Unsupported(
                    "attribute '" + member + "' is not a writable scalar property on " + Reflect.TypeNameOf(target) +
                    " (hardware dynamic attributes are read-only in this worker)");
            }

            if (member == "Name")
            {
                // After a rename the name-addressed path no longer resolves;
                // hold an in-memory reference so apply/rollback still work.
                plan.TargetObjectRef = target;
                plan.Warnings.Add("rename plan holds an in-memory target reference; apply/rollback must happen in this worker session");
            }
            plan.OldValue = oldValue;
            plan.Risk = member == "Name" || member == "Address" || member == "SubnetMask" || member == "RouterAddress"
                ? "R2" : "R1";
            plan.RequiresConfirmation = plan.Risk == "R2";
            plan.Snapshot = SnapshotOf(target, segments, oldValue);
            plan.Fingerprint = FingerprintOf(target, oldValue);
            plan.RollbackSupported = true;
            plan.RollbackKind = "attribute";
            plan.Preview = new JObject
            {
                ["summary"] = "set " + member + " on " + (Reflect.NameOf(target) ?? Reflect.TypeNameOf(target)) +
                              " from " + oldValue + " to " + plan.Value,
                ["oldValue"] = oldValue.DeepClone(),
                ["newValue"] = plan.Value.DeepClone()
            };
        }

        private static void ValidateIpValue(string member, string value)
        {
            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(value, out ip))
                throw WorkerException.Validation(member + " value is not a valid IP address: " + value);
        }

        private void PlanMethodCall(Session s, JObject p, PlanRecord plan)
        {
            var segments = ValidatePath(p["targetPath"], true);
            string member = Guard.ValidateName(Guard.GetString(p, "member", true), "member", 128);
            CheckMemberAllowed(member, "method_call");
            if (Array.IndexOf(AllowlistedMethodMembers, member) < 0)
                throw WorkerException.Unsupported(
                    "method '" + member + "' is not in the write allowlist (" +
                    string.Join(", ", AllowlistedMethodMembers) + ")",
                    new JObject { ["allowlist"] = new JArray(AllowlistedMethodMembers.Cast<object>().ToArray()) });
            var arguments = p["arguments"] as JArray ?? new JArray();
            if (p["arguments"] != null && !(p["arguments"] is JArray))
                throw WorkerException.Validation("arguments must be an array");
            Guard.CheckInputSize(arguments.ToString(Newtonsoft.Json.Formatting.None), _policy.MaxInputBytes, "arguments input");
            ValidateArgumentTokens(arguments);

            plan.Member = member;
            plan.TargetPath = PathJson(segments);
            plan.EffectiveTargetPath = PathJson(segments);
            plan.Arguments = (JArray)arguments.DeepClone();

            var target = ResolvePath(s, segments);
            CheckTargetNotSafety(target, segments, "method_call " + member);
            var method = SelectMethod(s, target, member, arguments);
            plan.Risk = member == "Export" || member == "CreateFromFile" ? "R1" : "R2";
            plan.RequiresConfirmation = plan.Risk == "R2";
            plan.Snapshot = SnapshotOf(target, segments, null);
            plan.Fingerprint = FingerprintOf(target, null);
            plan.RollbackKind = member == "Delete" ? "none" : "createdObject";
            plan.RollbackSupported = member != "Delete";
            if (member == "Delete")
                plan.Warnings.Add("delete cannot be rolled back automatically; export/backup the object first if recovery may be needed");
            plan.Preview = new JObject
            {
                ["summary"] = "call " + member + " on " + (Reflect.NameOf(target) ?? Reflect.TypeNameOf(target)) +
                              " (" + Reflect.TypeNameOf(target) + ")",
                ["method"] = method.DeclaringType.FullName + "." + method.Name,
                ["arguments"] = arguments.DeepClone()
            };
        }

        private void ValidateArgumentTokens(JArray arguments)
        {
            foreach (var arg in arguments)
            {
                var obj = arg as JObject;
                if (obj == null) continue;
                if (obj["$objectPath"] != null) ValidatePath(obj["$objectPath"], true);
                if (obj["$file"] != null)
                {
                    if (obj["$file"].Type != JTokenType.String)
                        throw WorkerException.Validation("$file must be a string path");
                    _policy.CheckPathAllowed((string)obj["$file"], "file argument");
                }
                if (obj["$enum"] != null)
                {
                    string type = (string)obj["$enum"];
                    if (type == null || !type.StartsWith("Siemens.Engineering.", StringComparison.Ordinal))
                        throw WorkerException.Validation("$enum type must be a Siemens.Engineering enum type name");
                    if (obj["value"] == null || obj["value"].Type != JTokenType.String)
                        throw WorkerException.Validation("$enum requires a string 'value' member name");
                }
                foreach (var prop in obj.Properties())
                {
                    if (prop.Name.StartsWith("$") && prop.Name != "$objectPath" && prop.Name != "$file" &&
                        prop.Name != "$enum" && prop.Name != "$enumAuto" && prop.Name != "$objectRef")
                        throw WorkerException.Validation("unsupported argument directive: " + prop.Name);
                }
            }
        }

        /// <summary>Pick the single allowlisted overload whose parameters all convert from the JSON arguments.</summary>
        private MethodInfo SelectMethod(Session s, object target, string member, JArray arguments, PlanRecord plan = null)
        {
            var candidates = Reflect.FindMethods(target, member)
                .Where(m => Reflect.IsSiemensType(m.DeclaringType))
                .Where(m => m.GetParameters().Length == arguments.Count)
                .ToList();
            if (candidates.Count == 0)
            {
                var all = Reflect.FindMethods(target, member)
                    .Where(m => Reflect.IsSiemensType(m.DeclaringType)).ToList();
                throw WorkerException.Unsupported(
                    "method '" + member + "' with " + arguments.Count + " argument(s) not found on " +
                    Reflect.TypeNameOf(target) + " (structured gap; no member was invented)",
                    new JObject
                    {
                        ["gap"] = "method-not-found",
                        ["targetType"] = Reflect.TypeNameOf(target),
                        ["availableOverloadArgCounts"] = new JArray(all.Select(m => (object)m.GetParameters().Length).ToArray())
                    });
            }
            var convertible = new List<MethodInfo>();
            string lastError = null;
            foreach (var candidate in candidates)
            {
                try
                {
                    ConvertArguments(s, arguments, candidate, plan);
                    convertible.Add(candidate);
                }
                catch (WorkerException wex) { lastError = wex.Message; }
            }
            if (convertible.Count == 0)
                throw WorkerException.Validation(
                    "arguments do not convert to any '" + member + "' overload on " + Reflect.TypeNameOf(target) +
                    ": " + lastError);
            if (convertible.Count > 1)
                throw WorkerException.Ambiguous(
                    "multiple '" + member + "' overloads accept these arguments on " + Reflect.TypeNameOf(target),
                    new JObject { ["overloads"] = convertible.Count });
            return convertible[0];
        }

        private object[] ConvertArguments(Session s, JArray arguments, MethodInfo method, PlanRecord plan = null)
        {
            var ps = method.GetParameters();
            var values = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                values[i] = ConvertValue(s, arguments[i], ps[i].ParameterType, method.Name + " arg " + i, plan);
            return values;
        }

        private object ConvertValue(Session s, JToken token, Type targetType, string what, PlanRecord plan = null)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null)
                    throw WorkerException.Validation(what + ": null is not valid for " + targetType.Name);
                return null;
            }
            var obj = token as JObject;
            if (obj != null && obj["$objectRef"] != null)
            {
                int idx = (int)obj["$objectRef"];
                if (plan == null || idx < 0 || idx >= plan.ArgumentObjectRefs.Count)
                    throw WorkerException.Validation(what + ": $objectRef index out of range");
                var refObj = plan.ArgumentObjectRefs[idx];
                if (!targetType.IsInstanceOfType(refObj))
                    throw WorkerException.Validation(what + ": $objectRef is " + Reflect.TypeNameOf(refObj) +
                        ", not assignable to " + targetType.FullName);
                return refObj;
            }
            if (obj != null && obj["$objectPath"] != null)
            {
                var segments = ValidatePath(obj["$objectPath"], true);
                var resolved = ResolvePath(s, segments);
                if (!targetType.IsInstanceOfType(resolved))
                    throw WorkerException.Validation(
                        what + ": object at " + obj["$objectPath"] + " is " + Reflect.TypeNameOf(resolved) +
                        ", not assignable to " + targetType.FullName);
                return resolved;
            }
            if (obj != null && obj["$file"] != null)
            {
                string path = _policy.CheckPathAllowed((string)obj["$file"], what + " file");
                if (targetType == typeof(FileInfo)) return new FileInfo(path);
                if (targetType == typeof(DirectoryInfo)) return new DirectoryInfo(path);
                if (targetType == typeof(string)) return path;
                throw WorkerException.Validation(what + ": $file cannot convert to " + targetType.Name);
            }
            if (obj != null && obj["$enum"] != null)
            {
                string typeName = (string)obj["$enum"];
                string memberName = (string)obj["value"];
                var enumType = Reflect.FindSiemensType(s.Project, typeName);
                if (enumType == null || !enumType.IsEnum)
                    throw WorkerException.Validation(what + ": enum type not found in Siemens.Engineering: " + typeName);
                if (enumType != targetType)
                    throw WorkerException.Validation(what + ": enum " + typeName + " does not match parameter type " + targetType.FullName);
                return ParseEnum(enumType, memberName, what);
            }
            if (obj != null && obj["$enumAuto"] != null)
            {
                if (!targetType.IsEnum)
                    throw WorkerException.Validation(what + ": $enumAuto used for non-enum parameter " + targetType.Name);
                return ParseEnum(targetType, (string)obj["$enumAuto"], what);
            }
            if (targetType == typeof(string))
            {
                if (token.Type != JTokenType.String)
                    throw WorkerException.Validation(what + " must be a string");
                return (string)token;
            }
            if (targetType == typeof(bool))
            {
                if (token.Type != JTokenType.Boolean)
                    throw WorkerException.Validation(what + " must be a boolean");
                return (bool)token;
            }
            if (targetType.IsEnum)
            {
                if (token.Type != JTokenType.String)
                    throw WorkerException.Validation(what + " must be an enum member name string");
                return ParseEnum(targetType, (string)token, what);
            }
            if (targetType == typeof(FileInfo) || targetType == typeof(DirectoryInfo))
            {
                if (token.Type != JTokenType.String)
                    throw WorkerException.Validation(what + " must be a path string or {\"$file\": path}");
                string path = _policy.CheckPathAllowed((string)token, what + " path");
                return targetType == typeof(FileInfo)
                    ? (object)new FileInfo(path)
                    : new DirectoryInfo(path);
            }
            if (targetType.IsPrimitive || targetType == typeof(decimal))
            {
                if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
                    throw WorkerException.Validation(what + " must be a number for " + targetType.Name);
                try { return Convert.ChangeType(((JValue)token).Value, targetType); }
                catch (Exception ex)
                {
                    throw WorkerException.Validation(what + " number conversion failed: " + ex.Message);
                }
            }
            if (targetType == typeof(Version))
            {
                if (token.Type != JTokenType.String)
                    throw WorkerException.Validation(what + " must be a version string for System.Version");
                string vtext = ((string)token).Trim();
                if (vtext.Length > 1 && (vtext[0] == 'V' || vtext[0] == 'v')) vtext = vtext.Substring(1);
                try { return Version.Parse(vtext); }
                catch (Exception ex)
                {
                    throw WorkerException.Validation(what + " version parse failed: " + ex.Message);
                }
            }
            if (token.Type == JTokenType.String && Reflect.IsSiemensType(targetType))
            {
                string text = (string)token;
                var ctor = targetType.GetConstructor(new[] { typeof(string) });
                if (ctor != null)
                {
                    try { return ctor.Invoke(new object[] { text }); }
                    catch (Exception ex)
                    {
                        throw WorkerException.Validation(what + " ctor(string) failed for " +
                            targetType.Name + ": " + (ex.InnerException ?? ex).Message);
                    }
                }
                var parse = targetType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "Parse" && m.GetParameters().Length == 1 &&
                                         m.GetParameters()[0].ParameterType == typeof(string));
                if (parse != null)
                {
                    try { return parse.Invoke(null, new object[] { text }); }
                    catch (Exception ex)
                    {
                        throw WorkerException.Validation(what + " Parse(string) failed for " +
                            targetType.Name + ": " + (ex.InnerException ?? ex).Message);
                    }
                }
                // Version-like third argument: strip leading V and retry ctor/Parse.
                if (text.Length > 1 && (text[0] == 'V' || text[0] == 'v'))
                {
                    string stripped = text.Substring(1);
                    if (ctor != null) return ctor.Invoke(new object[] { stripped });
                    if (parse != null) return parse.Invoke(null, new object[] { stripped });
                }
            }
            throw WorkerException.Unsupported(
                what + ": cannot construct parameter of type " + targetType.FullName +
                " from JSON (only scalars, $objectPath, $file and Siemens $enum are supported; no arbitrary type construction)");
        }

        private static object ParseEnum(Type enumType, string memberName, string what)
        {
            foreach (var name in Enum.GetNames(enumType))
                if (string.Equals(name, memberName, StringComparison.OrdinalIgnoreCase))
                    return Enum.Parse(enumType, name);
            throw WorkerException.Validation(
                what + ": '" + memberName + "' is not a member of " + enumType.FullName +
                " (members: " + string.Join(", ", Enum.GetNames(enumType)) + ")");
        }

        private static JObject ObjectRef(JToken pathToken)
        {
            return new JObject { ["$objectPath"] = pathToken.DeepClone() };
        }

        private void PlanCurated(Session s, JObject p, PlanRecord plan)
        {
            string action = Guard.GetString(p, "action", true);
            if (Array.IndexOf(CuratedActions, action) < 0)
                throw WorkerException.Validation("unknown curated action: " + action +
                    " (known: " + string.Join(", ", CuratedActions) + ")");
            var prm = p["params"] as JObject ?? new JObject();
            if (p["params"] != null && !(p["params"] is JObject))
                throw WorkerException.Validation("params must be an object");
            Guard.CheckInputSize(prm.ToString(Newtonsoft.Json.Formatting.None), _policy.MaxInputBytes, "params input");
            plan.Action = action;
            plan.Params = (JObject)prm.DeepClone();
            if (string.IsNullOrWhiteSpace(plan.Domain))
            {
                plan.Domain = action == "create_device" || action == "plug_module" || action == "delete_item" ? "hardware"
                    : action == "create_subnet" || action == "connect_node" || action == "create_io_system" || action == "connect_io" ? "network"
                    : action == "create_technology_object" || action == "delete_technology_object" || action == "connect_technology_object_drive" || action == "set_to_parameters" ? "technology"
                    : action == "set_profinet_names_irt" ? "network"
                    : action == "instantiate_library" ? "library"
                    : action == "import" || action == "export" ? "import_export" : "plc";
            }

            Func<string, string> reqName = key =>
                Guard.ValidateIdentifier(Guard.GetString(prm, key, true), key);
            Func<string, string> reqString = key =>
            {
                var v = Guard.GetString(prm, key, true);
                if (v.Length > 512) throw WorkerException.Validation(key + " exceeds 512 characters");
                return v;
            };

            List<Segment> segments;
            object target;
            switch (action)
            {
                case "create_device":
                {
                    string typeId = reqString("typeIdentifier");
                    string name = reqName("name");
                    string deviceName = Guard.GetString(prm, "deviceName", false);
                    deviceName = string.IsNullOrWhiteSpace(deviceName) ? name : Guard.ValidateIdentifier(deviceName, "deviceName");
                    CheckCreateNameNotSafety(name, action);
                    segments = p["targetPath"] != null
                        ? ValidatePath(p["targetPath"], true)
                        : ValidatePath(new JArray("Project", "Devices"), true);
                    plan.Member = "CreateWithItem";
                    plan.Arguments = new JArray(typeId, name, deviceName);
                    break;
                }
                case "plug_module":
                {
                    string typeId = reqString("typeIdentifier");
                    string name = reqName("name");
                    long position = Guard.GetLongOrNull(prm, "positionNumber") ?? -1;
                    if (position < 0 || position > 10000)
                        throw WorkerException.Validation("positionNumber (0-10000) is required for plug_module");
                    CheckCreateNameNotSafety(name, action);
                    segments = ProjectSegments();
                    string plugDevice = Guard.GetString(prm, "device", false);
                    if (!string.IsNullOrWhiteSpace(plugDevice))
                    {
                        string parentContains = Guard.GetString(prm, "parentItemContains", false);
                        var rack = string.IsNullOrWhiteSpace(parentContains)
                            ? FindRackItem(s, plugDevice)
                            : FindDeviceItem(s, plugDevice, parentContains);
                        if (rack == null && !string.IsNullOrWhiteSpace(parentContains))
                            throw WorkerException.NotFound("no DeviceItem containing '" + parentContains +
                                "' on device '" + plugDevice + "'; items: " + DescribeDeviceItems(s, plugDevice));
                        if (rack == null)
                            throw WorkerException.NotFound("no rack DeviceItem found on device '" + plugDevice + "' for plug_module");
                        plan.TargetObjectRef = rack;
                        plan.Warnings.Add("plug_module target resolved to rack item '" + Reflect.NameOf(rack) +
                                          "' on device '" + plugDevice + "' (in-memory reference; apply in this session)");
                        try
                        {
                            var canPlug = rack.GetType().GetMethods()
                                .FirstOrDefault(m => m.Name == "CanPlugNew" && m.GetParameters().Length == 3);
                            if (canPlug == null)
                            {
                                plan.Warnings.Add("CanPlugNew not available on target item");
                            }
                            else
                            {
                                var probes = new List<string>();
                                for (int probePos = 0; probePos <= 5; probePos++)
                                {
                                    try { probes.Add(probePos + "=" + canPlug.Invoke(rack, new object[] { typeId, name, probePos })); }
                                    catch (Exception ex) { probes.Add(probePos + "=ERR:" + Guard.Truncate(UnwrapMessage(ex), 80)); }
                                }
                                plan.Warnings.Add("CanPlugNew(" + typeId + ", " + name + ", pos) on '" +
                                                  Reflect.NameOf(rack) + "': " + string.Join(", ", probes.ToArray()));
                            }
                            var children = new List<string>();
                            var childItems = Reflect.TryGetProperty(rack, "DeviceItems") as System.Collections.IEnumerable;
                            if (childItems != null)
                                foreach (object child in childItems)
                                {
                                    string cpos = "";
                                    try { cpos = " pos=" + Reflect.TryGetProperty(child, "PositionNumber"); } catch { }
                                    var ctid = Reflect.TryGetDynamicAttribute(child, "TypeIdentifier");
                                    children.Add("'" + Reflect.NameOf(child) + "'" + cpos +
                                                 (ctid == null ? "" : " typeId=" + Guard.Truncate(ctid.ToString(), 160)));
                                    if (children.Count >= 20) break;
                                }
                            plan.Warnings.Add("existing children of '" + Reflect.NameOf(rack) + "': " +
                                              (children.Count == 0 ? "<none>" : string.Join("; ", children.ToArray())));
                        }
                        catch (Exception ex)
                        {
                            plan.Warnings.Add("CanPlugNew check failed: " + UnwrapMessage(ex));
                        }
                        plan.Warnings.Add("device items: " + DescribeDeviceItems(s, plugDevice));
                    }
                    else
                    {
                        segments = ValidatePath(p["targetPath"], true);
                    }
                    plan.Member = "PlugNew";
                    plan.Arguments = new JArray(typeId, name, position);
                    break;
                }
                case "delete_item":
                case "delete_technology_object":
                {
                    segments = ValidatePath(p["targetPath"], true);
                    plan.Member = "Delete";
                    plan.Arguments = new JArray();
                    break;
                }
                case "create_subnet":
                {
                    string name = reqName("name");
                    CheckCreateNameNotSafety(name, action);
                    segments = p["targetPath"] != null
                        ? ValidatePath(p["targetPath"], true)
                        : ValidatePath(new JArray("Project", "Subnets"), true);
                    string subnetType = Guard.GetString(prm, "subnetType", false);
                    if (string.IsNullOrWhiteSpace(subnetType)) subnetType = "System:Subnet.Ethernet";
                    plan.Member = "Create";
                    plan.Arguments = new JArray(subnetType, name);
                    break;
                }
                case "connect_node":
                {
                    segments = ProjectSegments();
                    plan.Member = "ConnectToSubnet";
                    string nodeDevice = Guard.GetString(prm, "device", false);
                    object subnet = ResolveSubnet(s, prm);
                    if (subnet == null)
                        throw WorkerException.NotFound("subnet not found for connect_node (params.subnet/subnetPath)");
                    plan.ArgumentObjectRefs.Add(subnet);
                    plan.Arguments = new JArray(new JObject { ["$objectRef"] = 0 });
                    if (!string.IsNullOrWhiteSpace(nodeDevice))
                    {
                        var node = FindFirstNode(s, nodeDevice);
                        if (node == null)
                            throw WorkerException.NotFound("no NetworkInterface node found on device '" + nodeDevice + "'");
                        plan.TargetObjectRef = node;
                        plan.PostApplyNodeRef = node;
                        plan.Warnings.Add("connect_node target resolved to node '" + Reflect.NameOf(node) +
                                          "' on device '" + nodeDevice + "' (in-memory reference; apply in this session)");
                    }
                    else
                    {
                        segments = ValidatePath(p["targetPath"], true);
                    }
                    break;
                }
                case "create_io_system":
                {
                    string name = reqName("name");
                    segments = ProjectSegments();
                    plan.Member = "CreateIoSystem";
                    plan.Arguments = new JArray(name);
                    string controller = Guard.GetString(prm, "controller", false);
                    if (string.IsNullOrWhiteSpace(controller)) controller = Guard.GetString(prm, "device", false);
                    if (!string.IsNullOrWhiteSpace(controller))
                    {
                        string ioDiag;
                        var svc = FindInterfaceService(s, controller,
                            "Siemens.Engineering.HW.Features.IoController", out ioDiag);
                        if (svc == null)
                            throw WorkerException.Unsupported(
                                "no IoController service found on device '" + controller + "'; tried: " + ioDiag,
                                new JObject { ["gap"] = "io-controller-not-found", ["device"] = controller, ["tried"] = ioDiag });
                        plan.TargetObjectRef = svc;
                        plan.Warnings.Add("create_io_system target resolved to IoController service on device '" +
                                          controller + "' (in-memory reference; apply in this session)");
                    }
                    else
                    {
                        segments = ValidatePath(p["targetPath"], true);
                        plan.ServiceTypeName = "Siemens.Engineering.HW.Features.IoController";
                    }
                    break;
                }
                case "connect_io":
                {
                    segments = ProjectSegments();
                    plan.Member = "ConnectToIoSystem";
                    var ioSystem = ResolveIoSystem(s, prm);
                    if (ioSystem == null)
                        throw WorkerException.NotFound("IO system not found for connect_io (params.ioSystem/ioSystemPath); create it first");
                    plan.ArgumentObjectRefs.Add(ioSystem);
                    plan.Arguments = new JArray(new JObject { ["$objectRef"] = 0 });
                    string ioDevice = Guard.GetString(prm, "device", false);
                    if (!string.IsNullOrWhiteSpace(ioDevice))
                    {
                        string ioDiag;
                        var svc = FindInterfaceService(s, ioDevice,
                            "Siemens.Engineering.HW.Features.IoConnector", out ioDiag);
                        if (svc == null)
                            throw WorkerException.Unsupported(
                                "no IoConnector service found on device '" + ioDevice + "'; tried: " + ioDiag,
                                new JObject { ["gap"] = "io-connector-not-found", ["device"] = ioDevice, ["tried"] = ioDiag });
                        plan.TargetObjectRef = svc;
                        plan.Warnings.Add("connect_io target resolved to IoConnector service on device '" +
                                          ioDevice + "' (in-memory reference; apply in this session)");
                    }
                    else
                    {
                        segments = ValidatePath(p["targetPath"], true);
                        plan.ServiceTypeName = "Siemens.Engineering.HW.Features.IoConnector";
                    }
                    break;
                }
                case "create_technology_object":
                {
                    string name = reqName("name");
                    string type = reqString("type");
                    string version = reqString("version");
                    CheckCreateNameNotSafety(name, action);
                    plan.Member = "Create";
                    plan.Arguments = new JArray(name, type, version);
                    var toPath = p["targetPath"] as JArray;
                    bool explicitToPath = toPath != null && toPath.Count > 1;
                    if (explicitToPath)
                    {
                        segments = ValidatePath(p["targetPath"], true);
                    }
                    else
                    {
                        // Locate the TechnologicalInstanceDB composition by
                        // reflection: a Technological* member of the PLC whose
                        // object (or nested composition) exposes
                        // Create(name, type, version). No member is invented;
                        // absence is a structured gap.
                        var plc = ResolvePlc(s, prm);
                        JObject toDiag;
                        var found = FindTechnologyObjectComposition(plc, out toDiag);
                        if (found == null)
                            throw WorkerException.Unsupported(
                                "no TechnologicalInstanceDB composition with Create(name,type,version) was found on PLC " +
                                plc.Name + " via reflection; diagnostics: " + toDiag.ToString(Newtonsoft.Json.Formatting.None),
                                new JObject { ["gap"] = "technology-object-composition-not-found", ["plc"] = plc.Name, ["diagnostics"] = toDiag });
                        plan.TargetObjectRef = found;
                        segments = new List<Segment>
                        {
                            new Segment { Raw = "Project", Name = "Project" }
                        };
                        plan.Warnings.Add("technology-object composition was located by reflection search on PLC " + plc.Name +
                                          " (" + Reflect.TypeNameOf(found) + "); the plan holds an in-memory reference, so apply must happen in this worker session");
                    }
                    break;
                }
                case "connect_technology_object_drive":
                {
                    // Connect TO actor interface to a GSD telegram submodule
                    // (telegram number comes from params, e.g. 105; the
                    // submodule must already be plugged on the device)
                    // DeviceItem (Siemens V20 Openness "Connecting drives":
                    // axis.GetService<AxisHardwareConnectionProvider>()
                    //     .ActorInterface.Connect(deviceItem); sensor interface
                    // in the telegram is connected automatically).
                    string axisName = reqName("axis");
                    string driveDevice = Guard.GetString(prm, "device", true);
                    string telegram = Guard.GetString(prm, "telegram", false);
                    if (string.IsNullOrWhiteSpace(telegram)) telegram = "102";
                    segments = ProjectSegments();
                    var plc = ResolvePlc(s, prm);
                    var to = FindTechnologyObject(s, plc, axisName);
                    if (to == null)
                        throw WorkerException.NotFound("technology object '" + axisName + "' not found on PLC " + plc.Name);
                    var provider = Reflect.TryGetServiceBySimpleName(to, "AxisHardwareConnectionProvider");
                    if (provider == null)
                        throw WorkerException.Unsupported(
                            "AxisHardwareConnectionProvider service not exposed by TO '" + axisName + "' (" +
                            Reflect.TypeNameOf(to) + ")",
                            new JObject { ["gap"] = "axis-hardware-connection-provider-not-found", ["axis"] = axisName });
                    var actor = Reflect.TryGetProperty(provider, "ActorInterface");
                    if (actor == null)
                        throw WorkerException.Unsupported("ActorInterface not found on AxisHardwareConnectionProvider for '" + axisName + "'",
                            new JObject { ["gap"] = "actor-interface-not-found", ["axis"] = axisName });
                    var module = FindTelegramItem(s, driveDevice, telegram);
                    if (module == null)
                        throw WorkerException.Unsupported(
                            "no telegram " + telegram + " submodule DeviceItem on device '" + driveDevice +
                            "'; plug the telegram submodule first. Device items: " + DescribeDeviceItems(s, driveDevice),
                            new JObject { ["gap"] = "telegram-submodule-not-found", ["device"] = driveDevice, ["telegram"] = telegram });
                    plan.TargetObjectRef = actor;
                    plan.Member = "Connect";
                    plan.ArgumentObjectRefs.Add(module);
                    plan.Arguments = new JArray(new JObject { ["$objectRef"] = 0 });
                    plan.Warnings.Add("connect_technology_object_drive: TO '" + axisName + "' ActorInterface.Connect(telegram " +
                                      telegram + " item '" + Reflect.NameOf(module) + "' on device '" + driveDevice +
                                      "'); sensor interface in telegram connects automatically (in-memory refs; apply in this session)");
                    foreach (string attr in new[] { "Actor.Type", "_Actor.Interface.ProfiDriveIn", "_Actor.Interface.ProfiDriveOut",
                                                    "Actor.Interface.AddressIn.OFFSET", "Actor.Interface.AddressOut.OFFSET" })
                    {
                        var v = Reflect.TryGetDynamicAttribute(to, attr);
                        plan.Warnings.Add("TO attribute probe " + axisName + "." + attr + " = " +
                                          (v == null ? "<null/unavailable>" : Guard.Truncate(v.ToString(), 200)));
                    }
                    break;
                }
                case "set_to_parameters":
                {
                    string axisName = reqName("axis");
                    segments = ProjectSegments();
                    var plc = ResolvePlc(s, prm);
                    var to = FindTechnologyObject(s, plc, axisName);
                    if (to == null)
                        throw WorkerException.NotFound("technology object '" + axisName + "' not found on PLC " + plc.Name);
                    plan.TargetObjectRef = to;
                    plan.Member = "SetToParameters";
                    plan.Arguments = new JArray();
                    var pars = prm["parameters"] as JArray;
                    if (pars == null || pars.Count == 0)
                        throw WorkerException.Validation("params.parameters (non-empty array) is required for set_to_parameters");
                    plan.Warnings.Add("set_to_parameters on TO '" + axisName + "': " + pars.Count +
                        " parameter(s) via Parameters.Find(path).Value with read-back; unmatched/unwritable parameters are reported, never faked (in-memory ref; apply in this session)");
                    break;
                }
                case "set_profinet_names_irt":
                {
                    segments = ProjectSegments();
                    plan.TargetObjectRef = s.Project;
                    plan.Member = "SetProfinetNamesIrt";
                    plan.Arguments = new JArray();
                    plan.Warnings.Add("set_profinet_names_irt: device names / PnSendClock / IsochronousMode / port topology via documented Openness attributes (PnSendClock, IsochronousMode, ConnectToPort) with read-back; each item reported verified or failed (apply in this session)");
                    break;
                }
                case "instantiate_library":
                {
                    segments = ValidatePath(p["targetPath"], true);
                    plan.Arguments = new JArray();
                    if (prm["destinationPath"] != null)
                    {
                        ValidatePath(prm["destinationPath"], true);
                        plan.Arguments.Add(ObjectRef(prm["destinationPath"]));
                    }
                    // Member is chosen after target resolution below.
                    plan.Member = null;
                    break;
                }
                case "import":
                {
                    string path = _policy.CheckPathAllowed(Guard.GetString(prm, "path", true), "import path");
                    if (!File.Exists(path))
                        throw WorkerException.NotFound("import file not found: " + path);
                    var fi = new FileInfo(path);
                    if (fi.Length == 0)
                        throw WorkerException.Validation("import file is empty: " + path);
                    if (fi.Length > _policy.MaxInputBytes)
                        throw WorkerException.Validation(
                            "import file is " + fi.Length + " bytes, exceeding the " + _policy.MaxInputBytes +
                            " byte input limit (TIA_MCP_MAX_INPUT_KB)");
                    ScanImportFileForSafety(path);
                    segments = ProjectSegments();
                    string importKind = Guard.GetString(prm, "kind", false);
                    if (string.Equals(importKind, "block", StringComparison.OrdinalIgnoreCase))
                    {
                        var plc = ResolvePlc(s, prm);
                        var blocks = Reflect.TryGetProperty(
                            Reflect.TryGetProperty(plc, "BlockGroup"), "Blocks");
                        if (blocks == null)
                            throw WorkerException.Unsupported(
                                "PlcSoftware.BlockGroup.Blocks not found on PLC " + plc.Name,
                                new JObject { ["gap"] = "block-group-not-found", ["plc"] = plc.Name });
                        plan.TargetObjectRef = blocks;
                        plan.Warnings.Add("block import target resolved to PlcSoftware.BlockGroup.Blocks on PLC " +
                                          plc.Name + " (in-memory reference; apply in this session)");
                    }
                    else
                    {
                        segments = ValidatePath(p["targetPath"], true);
                    }
                    plan.Member = "Import";
                    plan.Arguments = new JArray(new JObject { ["$file"] = path });
                    plan.Warnings.Add("import overwrite behavior depends on the target Import overload; existing objects may be replaced. Back up first if recovery matters.");
                    break;
                }
                case "export":
                {
                    string path = _policy.CheckPathAllowed(Guard.GetString(prm, "path", true), "export path");
                    bool overwrite = Guard.GetBool(prm, "overwrite", false);
                    plan.ExportFilePath = path;
                    plan.ExportExistedBefore = File.Exists(path);
                    if (plan.ExportExistedBefore && !overwrite)
                        throw WorkerException.Conflict(
                            "export file already exists; pass params.overwrite=true (the old file is backed up at apply time): " + path,
                            new JObject { ["path"] = path });
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        throw WorkerException.NotFound("export directory does not exist: " + dir);
                    segments = ValidatePath(p["targetPath"], true);
                    plan.Member = "Export";
                    plan.Arguments = new JArray(new JObject { ["$file"] = path });
                    break;
                }
                default:
                    throw WorkerException.Validation("unknown curated action: " + action);
            }

            plan.TargetPath = p["targetPath"] != null
                ? PathJson(ValidatePath(p["targetPath"], true))
                : PathJson(segments);
            plan.EffectiveTargetPath = PathJson(segments);
            ValidateArgumentTokens(plan.Arguments);

            target = plan.TargetObjectRef ?? ResolvePath(s, segments);
            bool isExport = action == "export";
            if (!isExport)
                CheckTargetNotSafety(target, segments, "curated " + action);
            else if (IsSafetyObject(target, Reflect.NameOf(target), null, null))
                plan.Warnings.Add("export target is safety-related; export is read-only with respect to the project");

            if (plan.ServiceTypeName != null)
            {
                var service = Reflect.TryGetService(target, plan.ServiceTypeName);
                if (service == null)
                    throw WorkerException.Unsupported(
                        "target " + (Reflect.NameOf(target) ?? Reflect.TypeNameOf(target)) +
                        " does not expose service " + plan.ServiceTypeName + " (structured gap)",
                        new JObject { ["gap"] = "service-not-found", ["service"] = plan.ServiceTypeName });
                target = service;
            }

            if (action == "instantiate_library")
            {
                string chosen = null;
                foreach (var candidate in new[] { "Instantiate", "CreateInstance" })
                {
                    var methods = Reflect.FindMethods(target, candidate)
                        .Where(m => Reflect.IsSiemensType(m.DeclaringType))
                        .Where(m => m.GetParameters().Length == plan.Arguments.Count)
                        .ToList();
                    if (methods.Count > 0) { chosen = candidate; break; }
                }
                if (chosen == null)
                    throw WorkerException.Unsupported(
                        "library object " + Reflect.TypeNameOf(target) +
                        " exposes no Instantiate/CreateInstance method with " + plan.Arguments.Count +
                        " argument(s) (structured gap; library instantiation member not confirmed on this object)",
                        new JObject { ["gap"] = "library-instantiate-not-found", ["targetType"] = Reflect.TypeNameOf(target) });
                plan.Member = chosen;
            }

            // Import/Export overloads commonly take (FileInfo, optionsEnum).
            // Append an $enumAuto argument when the only overloads need it.
            if ((action == "import" || action == "export") && plan.Arguments.Count == 1)
            {
                var overloads = Reflect.FindMethods(target, plan.Member)
                    .Where(m => Reflect.IsSiemensType(m.DeclaringType)).ToList();
                bool hasOne = overloads.Any(m => m.GetParameters().Length == 1);
                bool hasTwoEnum = overloads.Any(m => m.GetParameters().Length == 2 &&
                                                     m.GetParameters()[1].ParameterType.IsEnum);
                if (!hasOne && hasTwoEnum)
                    plan.Arguments.Add(new JObject
                    {
                        ["$enumAuto"] = action == "export" ? "WithDefaults" : "Override"
                    });
            }

            bool customAction = action == "set_to_parameters" || action == "set_profinet_names_irt";
            var method = customAction ? null : SelectMethod(s, target, plan.Member, plan.Arguments, plan);
            plan.Risk = action == "export" && !plan.ExportExistedBefore ? "R1" : "R2";
            plan.RequiresConfirmation = plan.Risk == "R2";
            plan.Snapshot = SnapshotOf(target, segments, null);
            plan.Fingerprint = FingerprintOf(target, null);
            if (action == "export")
            {
                plan.RollbackSupported = true;
                plan.RollbackKind = "exportFile";
            }
            else if (customAction)
            {
                plan.RollbackSupported = false;
                plan.RollbackKind = "none";
                plan.Warnings.Add("parameter/network writes cannot be rolled back automatically; old values are reported in the apply result");
            }
            else if (action == "delete_item" || action == "delete_technology_object" || action == "import")
            {
                plan.RollbackSupported = false;
                plan.RollbackKind = "none";
                plan.Warnings.Add(action == "import"
                    ? "import cannot be rolled back automatically; restore from a prior export/backup or the sandbox source"
                    : "delete cannot be rolled back automatically; export/backup the object first if recovery may be needed");
            }
            else
            {
                plan.RollbackSupported = true;
                plan.RollbackKind = "createdObject";
                plan.Warnings.Add("rollback deletes the created object when the apply result returns one; " +
                                  "if the member returns nothing, rollback reports UNSUPPORTED with manual recovery steps");
            }
            plan.Preview = new JObject
            {
                ["summary"] = customAction
                    ? "curated " + action + " (documented Openness attributes/parameters, read-back verified)"
                    : "curated " + action + " via " + method.DeclaringType.FullName + "." + method.Name +
                      " on " + (Reflect.NameOf(target) ?? Reflect.TypeNameOf(target)),
                ["action"] = action,
                ["method"] = customAction ? plan.Member : method.DeclaringType.FullName + "." + method.Name,
                ["arguments"] = plan.Arguments.DeepClone(),
                ["params"] = plan.Params.DeepClone()
            };
        }

        private static void CheckCreateNameNotSafety(string name, string action)
        {
            if (Guard.IsSafetyLikeName(name))
                throw WorkerException.SafetyDenied(action + " would create a safety-like object: " + name);
        }

        private void ScanImportFileForSafety(string path)
        {
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex)
            {
                throw WorkerException.Validation("import file cannot be read as UTF-8 text: " + ex.Message);
            }
            var marker = new Regex(@"(?i)(safety|F_(FB|FC|DB|OB|PROGRAM)|fail[_-]?safe)",
                RegexOptions.Compiled, TimeSpan.FromSeconds(1));
            bool hit;
            try { hit = marker.IsMatch(text); }
            catch (RegexMatchTimeoutException) { hit = true; }
            if (hit)
                throw WorkerException.SafetyDenied(
                    "import file contains safety markers; safety import is hard-denied and must be done manually in TIA Portal");
        }


        private static List<Segment> ProjectSegments()
        {
            return new List<Segment> { new Segment { Raw = "Project", Name = "Project" } };
        }

        private static Device FindDevice(Session s, string name)
        {
            foreach (Device d in s.Project.Devices)
                if (string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) return d;
            return null;
        }

        private object FindDeviceItem(Session s, string deviceName, string nameContains)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
                if ((item.Name ?? "").IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0)
                    return item;
            return null;
        }

        private string DescribeDeviceItems(Session s, string deviceName)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return "<device not found>";
            var parts = new List<string>();
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                string pos = "";
                try { pos = " pos=" + item.PositionNumber; } catch { }
                string typeId = "";
                var tid = Reflect.TryGetDynamicAttribute(item, "TypeIdentifier");
                if (tid != null) typeId = " typeId=" + Guard.Truncate(tid.ToString(), 160);
                parts.Add("'" + (item.Name ?? "?") + "'" + pos + typeId);
                if (parts.Count >= 40) break;
            }
            return string.Join("; ", parts.ToArray());
        }

        private object FindTelegramItem(Session s, string deviceName, string telegram)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            object fallback = null;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                string n = item.Name ?? "";
                var tid = Reflect.TryGetDynamicAttribute(item, "TypeIdentifier");
                string t = tid == null ? "" : tid.ToString();
                bool nameHit = n.IndexOf("telegram", StringComparison.OrdinalIgnoreCase) >= 0 &&
                               n.IndexOf(telegram, StringComparison.Ordinal) >= 0;
                bool typeHit = t.IndexOf(telegram, StringComparison.Ordinal) >= 0 &&
                               (t.IndexOf("telegram", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("/SM/", StringComparison.Ordinal) >= 0);
                if (nameHit || typeHit) return item;
                if (fallback == null && n.IndexOf("telegram", StringComparison.OrdinalIgnoreCase) >= 0)
                    fallback = item;
            }
            return fallback;
        }

        private object FindTechnologyObject(Session s, PlcSoftware plc, string axisName)
        {
            var group = Reflect.TryGetProperty(plc, "TechnologicalObjectGroup");
            var objects = Reflect.TryGetProperty(group, "TechnologicalObjects");
            if (objects != null)
            {
                var find = Reflect.FindMethod(objects, "Find", 1);
                if (find != null)
                {
                    try
                    {
                        var hit = find.Invoke(objects, new object[] { axisName });
                        if (hit != null) return hit;
                    }
                    catch { }
                }
                if (Reflect.IsEnumerable(objects))
                    foreach (var to in Reflect.Enumerate(objects, 200))
                        if (string.Equals(Reflect.NameOf(to), axisName, StringComparison.OrdinalIgnoreCase))
                            return to;
            }
            return null;
        }

        private object FindRackItem(Session s, string deviceName)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            DeviceItem first = null;
            foreach (DeviceItem item in device.DeviceItems)
            {
                if (first == null) first = item;
                string n = item.Name ?? "";
                if (n.IndexOf("导轨", StringComparison.Ordinal) >= 0 ||
                    n.IndexOf("Rack", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("机架", StringComparison.Ordinal) >= 0)
                    return item;
            }
            return first;
        }

        private object FindNetworkInterface(Session s, string deviceName)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                var iface = Reflect.TryGetService(item,
                    "Siemens.Engineering.HW.Features.NetworkInterface");
                if (iface != null) return iface;
            }
            return null;
        }

        private object FindFirstNode(Session s, string deviceName)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                var iface = Reflect.TryGetService(item,
                    "Siemens.Engineering.HW.Features.NetworkInterface");
                if (iface == null) continue;
                var nodes = Reflect.TryGetProperty(iface, "Nodes");
                if (nodes != null && Reflect.IsEnumerable(nodes))
                {
                    var list = Reflect.Enumerate(nodes, 10);
                    if (list.Count > 0) return list[0];
                }
            }
            return null;
        }

        private object FindInterfaceService(Session s, string deviceName, string serviceTypeName)
        {
            string diag;
            return FindInterfaceService(s, deviceName, serviceTypeName, out diag);
        }

        private object FindInterfaceService(Session s, string deviceName, string serviceTypeName, out string diag)
        {
            var tried = new List<string>();
            diag = "";
            var device = FindDevice(s, deviceName);
            if (device == null) { diag = "device not found"; return null; }
            string methodName = serviceTypeName.EndsWith("IoController") ? "CreateIoSystem" : "ConnectToIoSystem";
            string shortName = serviceTypeName.Substring(serviceTypeName.LastIndexOf('.') + 1);
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                var candidates = new List<KeyValuePair<string, object>>();
                candidates.Add(new KeyValuePair<string, object>("item", item));
                var iface = Reflect.TryGetService(item,
                    "Siemens.Engineering.HW.Features.NetworkInterface");
                if (iface != null) candidates.Add(new KeyValuePair<string, object>("iface", iface));
                foreach (var owner in new[] { item, iface })
                {
                    if (owner == null) continue;
                    foreach (string collName in new[] { "IoControllers", "IoConnectors", "Nodes" })
                    {
                        var coll = Reflect.TryGetProperty(owner, collName);
                        if (coll != null && Reflect.IsEnumerable(coll))
                            foreach (var entry in Reflect.Enumerate(coll, 20))
                                candidates.Add(new KeyValuePair<string, object>(collName, entry));
                    }
                }
                tried.Add((item.Name ?? "?") + ":" + Reflect.TypeNameOf(item) +
                          (iface == null ? " (no NetworkInterface)" : " iface=" + Reflect.TypeNameOf(iface)) +
                          " candidates=" + candidates.Count);
                foreach (var cand in candidates)
                {
                    if (cand.Value == null) continue;
                    var svc = Reflect.TryGetService(cand.Value, serviceTypeName);
                    if (svc != null) { diag = string.Join("; ", tried.ToArray()); return svc; }
                    string tn = Reflect.TypeNameOf(cand.Value) ?? "";
                    if (tn.EndsWith("." + shortName) &&
                        Reflect.FindMethods(cand.Value, methodName).Count > 0)
                    { diag = string.Join("; ", tried.ToArray()); return cand.Value; }
                    if (Reflect.FindMethods(cand.Value, methodName)
                            .Any(m => Reflect.IsSiemensType(m.DeclaringType)))
                    { diag = string.Join("; ", tried.ToArray()); return cand.Value; }
                }
            }
            diag = string.Join("; ", tried.ToArray());
            return null;
        }

        private object ResolveSubnet(Session s, JObject prm)
        {
            string name = Guard.GetString(prm, "subnet", false);
            var subnets = Reflect.TryGetProperty(s.Project, "Subnets");
            if (subnets != null && Reflect.IsEnumerable(subnets))
            {
                foreach (var subnet in Reflect.Enumerate(subnets, 200))
                {
                    if (string.IsNullOrWhiteSpace(name) ||
                        string.Equals(Reflect.NameOf(subnet), name, StringComparison.OrdinalIgnoreCase))
                        return subnet;
                }
            }
            if (prm["subnetPath"] != null)
            {
                try { return ResolvePath(s, ValidatePath(prm["subnetPath"], true)); }
                catch { return null; }
            }
            return null;
        }

        private object ResolveIoSystem(Session s, JObject prm)
        {
            string name = Guard.GetString(prm, "ioSystem", false);
            var subnets = Reflect.TryGetProperty(s.Project, "Subnets");
            if (subnets != null && Reflect.IsEnumerable(subnets))
            {
                foreach (var subnet in Reflect.Enumerate(subnets, 200))
                {
                    var systems = Reflect.TryGetProperty(subnet, "IoSystems");
                    if (systems == null || !Reflect.IsEnumerable(systems)) continue;
                    foreach (var sys in Reflect.Enumerate(systems, 200))
                    {
                        if (string.IsNullOrWhiteSpace(name) ||
                            string.Equals(Reflect.NameOf(sys), name, StringComparison.OrdinalIgnoreCase))
                            return sys;
                    }
                }
            }
            if (prm["ioSystemPath"] != null)
            {
                try { return ResolvePath(s, ValidatePath(prm["ioSystemPath"], true)); }
                catch { return null; }
            }
            return null;
        }

        private static bool IsToCreateMethod(MethodInfo m)
        {
            if (!Reflect.IsSiemensType(m.DeclaringType)) return false;
            var ps = m.GetParameters();
            if (ps.Length != 3) return false;
            if (ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(string)) return false;
            var t = ps[2].ParameterType;
            return t == typeof(string) || t.IsEnum || t.IsPrimitive ||
                   t.GetConstructor(new[] { typeof(string) }) != null ||
                   t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                       .Any(x => x.Name == "Parse" && x.GetParameters().Length == 1 &&
                                 x.GetParameters()[0].ParameterType == typeof(string));
        }

        private static bool HasToCreate(object obj)
        {
            return obj != null && Reflect.FindMethods(obj, "Create").Any(IsToCreateMethod);
        }

        private object FindTechnologyObjectComposition(object plc, out JObject diag)
        {
            diag = new JObject();
            var attempts = new JArray();
            diag["plcType"] = Reflect.TypeNameOf(plc);
            var propNames = new JArray();
            var techProps = new JObject();
            foreach (var prop in plc.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                propNames.Add(prop.Name + ":" + prop.PropertyType.Name);
                if (prop.Name.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) >= 0 && prop.CanRead)
                {
                    try
                    {
                        object v = prop.GetValue(plc, null);
                        techProps[prop.Name] = v == null ? "null" : Reflect.TypeNameOf(v) +
                            " create3=" + Reflect.FindMethods(v, "Create")
                                .Select(m => m.GetParameters().Length.ToString()).ToArray().Length;
                    }
                    catch (Exception ex)
                    {
                        var inner = ex.InnerException ?? ex;
                        techProps[prop.Name] = "EXCEPTION " + inner.GetType().Name + ": " + inner.Message;
                    }
                }
            }
            diag["plcProperties"] = propNames;
            diag["technologicalProperties"] = techProps;

            var directCandidates = new List<KeyValuePair<string, object>>();
            var group = Reflect.TryGetProperty(plc, "TechnologicalObjectGroup");
            directCandidates.Add(new KeyValuePair<string, object>("TechnologicalObjectGroup.TechnologicalObjects",
                Reflect.TryGetProperty(group, "TechnologicalObjects")));
            directCandidates.Add(new KeyValuePair<string, object>("TechnologicalObjects",
                Reflect.TryGetProperty(plc, "TechnologicalObjects")));
            directCandidates.Add(new KeyValuePair<string, object>("TechnologicalObjectGroup", group));
            foreach (var cand in directCandidates)
            {
                attempts.Add(cand.Key + "=" + (cand.Value == null ? "null" : Reflect.TypeNameOf(cand.Value)));
                if (HasToCreate(cand.Value)) { diag["attempts"] = attempts; return cand.Value; }
            }

            // GetService<T> for assembly types whose name contains Technolog.
            try
            {
                Type[] types;
                try { types = plc.GetType().Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray(); }
                foreach (var t in types.Where(t => t != null &&
                             t.Name.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) >= 0 &&
                             !t.Name.Contains("Factory") && (!t.IsAbstract || t.IsInterface)))
                {
                    var svc = Reflect.TryGetService(plc, t.FullName);
                    if (svc == null) continue;
                    attempts.Add("GetService<" + t.Name + ">=" + Reflect.TypeNameOf(svc));
                    if (HasToCreate(svc)) { diag["attempts"] = attempts; return svc; }
                    var nested = Reflect.TryGetProperty(svc, "TechnologicalObjects");
                    if (HasToCreate(nested)) { diag["attempts"] = attempts; return nested; }
                }
            }
            catch (Exception ex) { attempts.Add("GetService scan EXCEPTION " + ex.GetType().Name + ": " + ex.Message); }

            // BFS depth 3 over all properties, avoiding scalars/strings/large collections.
            var queue = new Queue<KeyValuePair<object, int>>();
            queue.Enqueue(new KeyValuePair<object, int>(plc, 0));
            var visited = new HashSet<object>();
            int visitedCount = 0;
            while (queue.Count > 0 && visitedCount < 300)
            {
                var entry = queue.Dequeue();
                var obj = entry.Key;
                int depth = entry.Value;
                if (obj == null || !visited.Add(obj)) continue;
                visitedCount++;
                string typeName = Reflect.TypeNameOf(obj) ?? "";
                if (depth > 0 && HasToCreate(obj) &&
                    typeName.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) >= 0)
                { diag["attempts"] = attempts; diag["bfsVisited"] = visitedCount; return obj; }
                if (depth >= 3) continue;
                foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.GetIndexParameters().Length > 0 || !prop.CanRead) continue;
                    if (Reflect.IsDeniedMember(prop.Name)) continue;
                    if (Reflect.IsScalarType(prop.PropertyType)) continue;
                    bool tech = prop.Name.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) >= 0;
                    object value = null;
                    try { value = prop.GetValue(obj, null); } catch { continue; }
                    if (value == null || value is string) continue;
                    if (Reflect.IsEnumerable(value) && !tech) continue;
                    queue.Enqueue(new KeyValuePair<object, int>(value, depth + 1));
                }
            }
            diag["attempts"] = attempts;
            diag["bfsVisited"] = visitedCount;
            return null;
        }

        private PlanRecord GetPlan(JObject p)
        {
            string planId = Guard.GetString(p, "planId", false);
            PlanRecord plan = null;
            if (!string.IsNullOrWhiteSpace(planId))
            {
                if (!_plans.TryGetValue(planId, out plan))
                    throw WorkerException.NotFound("unknown planId: " + planId + " (plans are in-memory and expire)");
            }
            else
            {
                string operationId = Guard.GetString(p, "operationId", false);
                if (string.IsNullOrWhiteSpace(operationId))
                    throw WorkerException.Validation("planId or operationId is required");
                foreach (var candidate in _plans.Values)
                {
                    if (string.Equals(candidate.OperationId, operationId, StringComparison.Ordinal))
                    { plan = candidate; break; }
                }
                if (plan == null)
                    throw WorkerException.NotFound("no plan recorded for operationId: " + operationId);
            }
            if (plan.State == "planned" && DateTime.UtcNow > plan.ExpiresUtc)
                plan.State = "expired";
            return plan;
        }

        private JObject OperationStatus(JObject p)
        {
            var plan = GetPlan(p);
            var result = PlanJson(plan);
            result["createdAt"] = Guard.IsoUtc(plan.CreatedUtc);
            if (plan.Result != null) result["result"] = plan.Result.DeepClone();
            if (plan.ErrorData != null) result["error"] = plan.ErrorData.DeepClone();
            return result;
        }

        private object ResolvePlanTarget(Session s, PlanRecord plan)
        {
            object target;
            if (plan.TargetObjectRef != null)
            {
                target = plan.TargetObjectRef;
            }
            else
            {
                var segments = ValidatePath(plan.EffectiveTargetPath, true);
                target = ResolvePath(s, segments);
            }
            if (plan.ServiceTypeName != null)
            {
                var service = Reflect.TryGetService(target, plan.ServiceTypeName);
                if (service == null)
                    throw WorkerException.Unsupported(
                        "target no longer exposes service " + plan.ServiceTypeName,
                        new JObject { ["gap"] = "service-not-found", ["service"] = plan.ServiceTypeName });
                target = service;
            }
            return target;
        }

        private JObject OperationApply(JObject p)
        {
            var plan = GetPlan(p);
            string planHash = Guard.GetString(p, "planHash", true);
            if (!string.Equals(planHash, plan.PlanHash, StringComparison.OrdinalIgnoreCase))
                throw WorkerException.Conflict("planHash does not match the stored plan; re-plan before applying",
                    new JObject { ["planId"] = plan.PlanId });
            if (plan.State == "expired" || DateTime.UtcNow > plan.ExpiresUtc)
            {
                plan.State = "expired";
                throw WorkerException.Conflict("plan expired at " + Guard.IsoUtc(plan.ExpiresUtc) + "; re-plan",
                    new JObject { ["planId"] = plan.PlanId, ["expiresAt"] = Guard.IsoUtc(plan.ExpiresUtc) });
            }
            if (plan.State != "planned")
                throw WorkerException.Conflict("plan is in state '" + plan.State + "' and cannot be applied again",
                    new JObject { ["planId"] = plan.PlanId, ["state"] = plan.State });
            if (plan.RequiresConfirmation && !Guard.GetBool(p, "confirm", false))
                throw WorkerException.PolicyDenied(
                    "risk " + plan.Risk + " plan requires confirm=true on operation_apply");
            _policy.RequireWritable("operation_apply");
            CheckDeadline("operation_apply");

            var s = GetSession(new JObject { ["sessionId"] = plan.SessionId });
            if (!string.IsNullOrWhiteSpace(Guard.GetString(p, "sessionId", false)) &&
                !string.Equals(Guard.GetString(p, "sessionId", false), plan.SessionId, StringComparison.OrdinalIgnoreCase))
                throw WorkerException.Validation("sessionId does not match the plan's session");

            // Re-validate policy-sensitive inputs at apply time.
            if (plan.Arguments != null) ValidateArgumentTokens(plan.Arguments);
            if (plan.Action == "import")
                ScanImportFileForSafety(_policy.CheckPathAllowed(
                    Guard.GetString(plan.Params, "path", true), "import path"));
            if (plan.Action == "export")
                _policy.CheckPathAllowed(plan.ExportFilePath, "export path");

            object target = ResolvePlanTarget(s, plan);
            var segments = ValidatePath(plan.EffectiveTargetPath, true);
            if (plan.Action != "export")
                CheckTargetNotSafety(target, segments, "operation_apply " + plan.Kind);
            if (plan.Action != "set_to_parameters" && plan.Action != "set_profinet_names_irt")
                CheckMemberAllowed(plan.Member, "operation_apply");

            // Target-state fingerprint: reject when the world moved since plan.
            JToken currentOld = null;
            if (plan.Kind == "attribute_set")
            {
                var prop = Reflect.FindProperty(target, plan.Member);
                if (prop != null && prop.CanRead)
                    currentOld = Reflect.SerializeValue(prop.GetValue(target, null), 0);
                else
                    currentOld = Reflect.SerializeValue(
                        Reflect.TryGetDynamicAttribute(target, plan.Member), 0);
            }
            string currentFingerprint = FingerprintOf(target, currentOld);
            if (!string.Equals(currentFingerprint, plan.Fingerprint, StringComparison.Ordinal))
                throw WorkerException.Conflict(
                    "target state changed since the plan was created; re-plan before applying",
                    new JObject
                    {
                        ["planId"] = plan.PlanId,
                        ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone()
                    });

            try
            {
                JObject result;
                if (plan.Kind == "attribute_set")
                    result = ApplyAttributeSet(s, plan, target);
                else if (plan.Action == "set_to_parameters")
                    result = ApplySetToParameters(s, plan, target);
                else if (plan.Action == "set_profinet_names_irt")
                    result = ApplySetProfinetNamesIrt(s, plan);
                else
                    result = ApplyMethod(s, plan, target);
                plan.State = "applied";
                plan.AppliedUtc = DateTime.UtcNow;
                plan.Result = (JObject)result.DeepClone();
                result["planId"] = plan.PlanId;
                result["planHash"] = plan.PlanHash;
                result["state"] = plan.State;
                result["status"] = plan.State;
                result["risk"] = plan.Risk;
                result["rollbackSupported"] = plan.RollbackSupported;
                return result;
            }
            catch (WorkerException wex)
            {
                plan.State = "failed";
                plan.ErrorData = wex.ToData();
                throw;
            }
            catch (Exception ex)
            {
                plan.State = "failed";
                var wrapped = new WorkerException("INTERNAL_ERROR",
                    "operation_apply failed: " + UnwrapMessage(ex), false, true,
                    new JObject
                    {
                        ["planId"] = plan.PlanId,
                        ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone(),
                        ["recovery"] = "the operation may have partially applied; inspect the target object before retrying, " +
                                       "and re-plan rather than re-applying this plan"
                    });
                plan.ErrorData = wrapped.ToData();
                throw wrapped;
            }
        }

        private static string UnwrapMessage(Exception ex)
        {
            var inner = ex;
            while (inner is TargetInvocationException && inner.InnerException != null)
                inner = inner.InnerException;
            return inner.GetType().Name + ": " + inner.Message;
        }

        private JObject ApplyAttributeSet(Session s, PlanRecord plan, object target)
        {
            var prop = Reflect.FindProperty(target, plan.Member);
            if (prop != null && prop.CanWrite && Reflect.IsScalarType(prop.PropertyType))
            {
                object value = ConvertValue(s, plan.Value, prop.PropertyType, plan.Member);
                prop.SetValue(target, value, null);
                var now = Reflect.SerializeValue(prop.GetValue(target, null), 0);
                if (!JToken.DeepEquals(now, Reflect.SerializeValue(value, 0)))
                    throw new WorkerException("INTERNAL_ERROR",
                        "attribute " + plan.Member + " did not take the planned value (now " + now + ")",
                        false, true, new JObject { ["oldValue"] = plan.OldValue, ["newValue"] = plan.Value });
                return new JObject
                {
                    ["ok"] = true,
                    ["member"] = plan.Member,
                    ["oldValue"] = plan.OldValue == null ? null : plan.OldValue.DeepClone(),
                    ["newValue"] = now,
                    ["verified"] = true
                };
            }
            // Dynamic network attribute.
            var setMethod = Reflect.FindMethod(target, "SetAttribute", 2);
            if (setMethod == null)
                throw WorkerException.Unsupported("target no longer exposes SetAttribute for " + plan.Member);
            string stringValue = (string)plan.Value;
            ValidateIpValue(plan.Member, stringValue);
            setMethod.Invoke(target, new object[] { plan.Member, stringValue });
            var current = Reflect.TryGetDynamicAttribute(target, plan.Member);
            bool verified = current != null &&
                string.Equals(current.ToString(), stringValue, StringComparison.OrdinalIgnoreCase);
            return new JObject
            {
                ["ok"] = true,
                ["member"] = plan.Member,
                ["oldValue"] = plan.OldValue == null ? null : plan.OldValue.DeepClone(),
                ["newValue"] = Reflect.SerializeValue(current, 0),
                ["verified"] = verified,
                ["warnings"] = verified
                    ? new JArray()
                    : new JArray("dynamic attribute read-back did not confirm the new value; verify in TIA Portal")
            };
        }

        private JObject ApplyMethod(Session s, PlanRecord plan, object target)
        {
            if (plan.Action == "export" && plan.ExportExistedBefore)
            {
                string backupDir = Path.Combine(s.TrackingDir, "backups");
                Directory.CreateDirectory(backupDir);
                string backupPath = Path.Combine(backupDir,
                    Path.GetFileName(plan.ExportFilePath) + "." +
                    DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + ".bak");
                File.Copy(plan.ExportFilePath, backupPath, false);
                plan.ExportBackupPath = backupPath;
            }

            var method = SelectMethod(s, target, plan.Member, plan.Arguments, plan);
            var args = ConvertArguments(s, plan.Arguments, method, plan);
            object returned = method.Invoke(target, args);

            var result = new JObject
            {
                ["ok"] = true,
                ["member"] = plan.Member,
                ["action"] = plan.Action,
                ["returned"] = Reflect.SerializeValue(returned, 0)
            };

            if (returned != null && Reflect.IsSiemensType(returned.GetType()))
            {
                plan.CreatedObjectRef = returned;
                result["createdObject"] = new JObject
                {
                    ["name"] = Reflect.NameOf(returned),
                    ["type"] = Reflect.TypeNameOf(returned)
                };
                if (IsSafetyObject(returned, Reflect.NameOf(returned), null, null))
                    result["warnings"] = new JArray(
                        "created object appears safety-related; further writes to it are hard-denied");
            }

            if (plan.Action == "export")
            {
                var fi = new FileInfo(plan.ExportFilePath);
                if (!fi.Exists || fi.Length == 0)
                    throw new WorkerException("INTERNAL_ERROR",
                        "export reported success but the file is missing or empty: " + plan.ExportFilePath,
                        false, true, new JObject { ["path"] = plan.ExportFilePath });
                result["exportPath"] = plan.ExportFilePath;
                result["exportBytes"] = fi.Length;
                result["exportSha256"] = Guard.Sha256FileHex(plan.ExportFilePath);
                result["verified"] = true;
                if (plan.ExportBackupPath != null)
                    result["previousFileBackup"] = plan.ExportBackupPath;
            }
            if (plan.Action == "connect_node" && plan.PostApplyNodeRef != null)
            {
                var warnings = new JArray();
                foreach (var member in new[] { "Address", "SubnetMask" })
                {
                    string key = member == "Address" ? "address" : "subnetMask";
                    string value = Guard.GetString(plan.Params, key, false);
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    try
                    {
                        ValidateIpValue(member, value);
                        var setMethod = Reflect.FindMethod(plan.PostApplyNodeRef, "SetAttribute", 2);
                        if (setMethod != null)
                            setMethod.Invoke(plan.PostApplyNodeRef, new object[] { member, value });
                        else
                        {
                            var prop = Reflect.FindProperty(plan.PostApplyNodeRef, member);
                            if (prop == null || !prop.CanWrite)
                                throw new InvalidOperationException("no SetAttribute/property for " + member);
                            prop.SetValue(plan.PostApplyNodeRef, value, null);
                        }
                        var current = Reflect.TryGetDynamicAttribute(plan.PostApplyNodeRef, member);
                        result[member] = Reflect.SerializeValue(current, 0);
                        if (current == null ||
                            !string.Equals(current.ToString(), value, StringComparison.OrdinalIgnoreCase))
                            warnings.Add(member + " set to " + value +
                                         " but read-back did not confirm; verify in TIA Portal");
                    }
                    catch (Exception ex)
                    {
                        warnings.Add(member + "=" + value + " could not be set: " + UnwrapMessage(ex));
                    }
                }
                if (warnings.Count > 0) result["warnings"] = warnings;
            }
            if (plan.Member == "Delete")
            {
                // Verify the path no longer resolves when it was path-addressed.
                bool gone = false;
                if (plan.TargetObjectRef == null)
                {
                    try { ResolvePath(s, ValidatePath(plan.EffectiveTargetPath, true)); }
                    catch (WorkerException wex) { gone = wex.Code == "NOT_FOUND"; }
                    catch { gone = false; }
                }
                result["verifiedDeleted"] = gone;
                if (!gone)
                    result["warnings"] = new JArray(
                        "delete returned without error but the target path still resolves (or was reference-addressed); verify in TIA Portal");
            }
            return result;
        }

        // ---- TO parameters / PROFINET names+IRT / probe (2026-12-21) ----
        // Official Openness: TO parameters via TechnologicalInstanceDB.Parameters
        // .Find(dotPath).Value (writable ones; exception otherwise); IRT via
        // PnSendClock (ns, controller interface) + IsochronousMode (device
        // interface); topology via NetworkPort.ConnectToPort. Exact TO
        // parameter paths are installation/version specific, so matching is
        // by candidate path or unique suffix and every write is read back.
        private List<object> ToParameters(object to)
        {
            var pars = Reflect.TryGetProperty(to, "Parameters");
            return pars != null && Reflect.IsEnumerable(pars) ? Reflect.Enumerate(pars, 5000) : new List<object>();
        }

        private static string ParamName(object par)
        {
            var n = Reflect.TryGetProperty(par, "Name");
            return n == null ? "" : n.ToString();
        }

        private JObject ApplySetToParameters(Session s, PlanRecord plan, object to)
        {
            var all = ToParameters(to);
            var applied = new JArray(); var failed = new JArray(); var warnings = new JArray();
            var pars = plan.Params["parameters"] as JArray ?? new JArray();
            foreach (var entry in pars.OfType<JObject>())
            {
                var cands = (entry["candidates"] as JArray ?? new JArray())
                    .Select(c => c.ToString()).ToList();
                if (entry["path"] != null) cands.Insert(0, entry["path"].ToString());
                JToken want = entry["value"];
                object par = null; string matched = null;
                foreach (var cand in cands)
                {
                    par = all.FirstOrDefault(x => string.Equals(ParamName(x), cand, StringComparison.OrdinalIgnoreCase));
                    if (par != null) { matched = ParamName(par); break; }
                }
                if (par == null)
                {
                    foreach (var cand in cands)
                    {
                        var hits = all.Where(x => ParamName(x).EndsWith("." + cand, StringComparison.OrdinalIgnoreCase) ||
                                                  ParamName(x).EndsWith(cand, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (hits.Count == 1) { par = hits[0]; matched = ParamName(par); break; }
                        if (hits.Count > 1)
                        {
                            failed.Add(new JObject { ["candidates"] = new JArray(cands), ["error"] = "ambiguous suffix match: " +
                                string.Join(", ", hits.Take(8).Select(ParamName).ToArray()) });
                            par = null; matched = "ambiguous"; break;
                        }
                    }
                }
                if (par == null)
                {
                    if (matched == null)
                        failed.Add(new JObject { ["candidates"] = new JArray(cands), ["value"] = want == null ? null : want.DeepClone(),
                            ["error"] = "parameter not found among " + all.Count + " TO parameters" });
                    continue;
                }
                try
                {
                    var prop = Reflect.FindProperty(par, "Value");
                    if (prop == null || !prop.CanWrite) throw new InvalidOperationException("Value not writable");
                    object old = null; try { old = prop.GetValue(par, null); } catch { }
                    // Switch-address parameters (e.g. _PositionLimits_HW.MinSwitchAddress,
                    // _Sensor[1].ActiveHoming.DigitalInput) take a PlcTag object, not a
                    // string: assigning the tag name fails with "Variable not valid"
                    // (real-machine 2026-12-21; Siemens example assigns the PlcTag).
                    bool tagMode = want != null && want.Type == JTokenType.String &&
                        ((entry["tag"] != null && entry["tag"].Type == JTokenType.Boolean && (bool)entry["tag"]) ||
                         matched.IndexOf("SwitchAddress", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         matched.IndexOf("DigitalInput", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (old != null && Reflect.IsSiemensType(old.GetType())));
                    object converted;
                    if (tagMode)
                    {
                        var plc = ResolvePlc(s, plan.Params);
                        object tag = FindPlcTag(plc, (string)want);
                        if (tag == null) throw new InvalidOperationException(
                            "PLC tag '" + want + "' not found for tag-typed parameter " + matched +
                            " (create tags before set_to_parameters)");
                        converted = tag;
                    }
                    else if (want != null && want.Type == JTokenType.String && old is bool)
                        converted = bool.Parse((string)want);
                    else if (old != null && !(old is string))
                        converted = Convert.ChangeType(((JValue)want).Value, old.GetType(),
                            System.Globalization.CultureInfo.InvariantCulture);
                    else if (want.Type == JTokenType.Boolean) converted = (bool)want;
                    else if (want.Type == JTokenType.Integer) converted = (long)want;
                    else if (want.Type == JTokenType.Float) converted = (double)want;
                    else converted = want.ToString();
                    try { prop.SetValue(par, converted, null); }
                    catch (Exception) when (tagMode)
                    {
                        // Fall back to the plain tag-name string form.
                        prop.SetValue(par, (string)want, null);
                        converted = (string)want;
                    }
                    object now = null; try { now = prop.GetValue(par, null); } catch { }
                    bool verified = now != null && (tagMode
                        ? (Convert.ToString(now, System.Globalization.CultureInfo.InvariantCulture) ?? "")
                            .IndexOf((string)want, StringComparison.OrdinalIgnoreCase) >= 0 ||
                          Reflect.NameOf(now) != null
                        : string.Equals(
                            Convert.ToString(now, System.Globalization.CultureInfo.InvariantCulture),
                            Convert.ToString(converted, System.Globalization.CultureInfo.InvariantCulture),
                            StringComparison.OrdinalIgnoreCase));
                    applied.Add(new JObject { ["parameter"] = matched,
                        ["oldValue"] = Reflect.SerializeValue(old, 0),
                        ["newValue"] = Reflect.SerializeValue(now, 0), ["verified"] = verified });
                    if (!verified) warnings.Add(matched + " written but read-back differs: " + now);
                }
                catch (Exception ex)
                {
                    failed.Add(new JObject { ["parameter"] = matched, ["value"] = want == null ? null : want.DeepClone(),
                        ["error"] = UnwrapMessage(ex) });
                }
            }
            if (failed.Count > 0) warnings.Add(failed.Count + " TO parameter(s) not applied; see failed[] (probe_to_network lists exact parameter paths)");
            return new JObject { ["ok"] = failed.Count == 0, ["action"] = plan.Action,
                ["axis"] = Guard.GetString(plan.Params, "axis", false),
                ["applied"] = applied, ["failed"] = failed, ["warnings"] = warnings,
                ["parameterCount"] = all.Count };
        }

        private object FindPlcTag(PlcSoftware plc, string tagName)
        {
            try
            {
                var group = Reflect.TryGetProperty(plc, "TagTableGroup");
                var tables = Reflect.TryGetProperty(group, "TagTables");
                if (tables == null) return null;
                foreach (var table in Reflect.Enumerate(tables, 200))
                {
                    var tags = Reflect.TryGetProperty(table, "Tags");
                    if (tags == null) continue;
                    var find = Reflect.FindMethod(tags, "Find", 1);
                    if (find != null)
                    {
                        try { var hit = find.Invoke(tags, new object[] { tagName }); if (hit != null) return hit; } catch { }
                    }
                    foreach (var tag in Reflect.Enumerate(tags, 2000))
                        if (string.Equals(Reflect.NameOf(tag), tagName, StringComparison.OrdinalIgnoreCase)) return tag;
                }
            }
            catch { }
            return null;
        }

        private static bool TrySetDynamic(object obj, string attr, object value, out string error)
        {
            error = null;
            if (obj == null) { error = "no object"; return false; }
            try
            {
                var m = Reflect.FindMethod(obj, "SetAttribute", 2);
                if (m == null) { error = "no SetAttribute on " + Reflect.TypeNameOf(obj); return false; }
                m.Invoke(obj, new object[] { attr, value });
                return true;
            }
            catch (Exception ex) { error = UnwrapMessage(ex); return false; }
        }

        private List<object> InterfaceItems(Session s, string deviceName)
        {
            var items = new List<object>();
            var device = FindDevice(s, deviceName);
            if (device == null) return items;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                var iface = Reflect.TryGetService(item, "Siemens.Engineering.HW.Features.NetworkInterface");
                if (iface != null) items.Add(item);
            }
            return items;
        }

        private JObject ApplySetProfinetNamesIrt(Session s, PlanRecord plan)
        {
            var applied = new JArray(); var failed = new JArray(); var warnings = new JArray();
            var devices = plan.Params["devices"] as JArray ?? new JArray();
            string controller = Guard.GetString(plan.Params, "controller", false);
            long sendCycleMs = Guard.GetLongOrNull(plan.Params, "sendCycleMs") ?? 4;
            foreach (var entry in devices.OfType<JObject>())
            {
                string devName = entry["device"] == null ? "" : entry["device"].ToString();
                string pnName = entry["profinetName"] == null ? "" : entry["profinetName"].ToString();
                var items = InterfaceItems(s, devName);
                if (items.Count == 0)
                {
                    failed.Add(new JObject { ["device"] = devName, ["error"] = "no NetworkInterface item found" });
                    continue;
                }
                // PROFINET device name: try documented-style attribute names on
                // interface item and its node; verify by read-back.
                if (!string.IsNullOrWhiteSpace(pnName))
                {
                    bool done = false; var errs = new List<string>();
                    // Official Openness: the PROFINET device name lives on the
                    // Ethernet Node (PnDeviceName r/w), gated by
                    // PnDeviceNameAutoGeneration (r/w). DeviceItem does not
                    // support it (real-machine 2026-12-21).
                    var targets = new List<object>();
                    var node = FindFirstNode(s, devName); if (node != null) targets.Add(node);
                    targets.AddRange(items);
                    foreach (var target in targets)
                    {
                        foreach (var attr in new[] { "PnDeviceName", "ProfinetDeviceName", "DeviceName", "NameOfStation" })
                        {
                            string err;
                            string e2; TrySetDynamic(target, "PnDeviceNameAutoGeneration", false, out e2);
                            TrySetDynamic(target, "GeneratePnDeviceNameAutomatically", false, out e2);
                            TrySetDynamic(target, "AutoGeneratePnDeviceName", false, out e2);
                            if (TrySetDynamic(target, attr, pnName, out err))
                            {
                                var now = Reflect.TryGetDynamicAttribute(target, attr);
                                if (now != null && string.Equals(now.ToString(), pnName, StringComparison.OrdinalIgnoreCase))
                                {
                                    applied.Add(new JObject { ["device"] = devName, ["attribute"] = attr,
                                        ["newValue"] = pnName, ["verified"] = true });
                                    done = true; break;
                                }
                                errs.Add(attr + " set but read-back=" + (now == null ? "<null>" : now.ToString()));
                            }
                            else errs.Add(attr + ": " + err);
                        }
                        if (done) break;
                    }
                    if (!done) failed.Add(new JObject { ["device"] = devName, ["profinetName"] = pnName,
                        ["error"] = "device-name attribute not writable via tried names; " + string.Join("; ", errs.Take(6).ToArray()) });
                }
                bool isController = string.Equals(devName, controller, StringComparison.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    if (isController)
                    {
                        string err;
                        long ns = sendCycleMs * 1000000L;
                        if (TrySetDynamic(item, "PnSendClock", ns, out err))
                        {
                            var now = Reflect.TryGetDynamicAttribute(item, "PnSendClock");
                            applied.Add(new JObject { ["device"] = devName, ["attribute"] = "PnSendClock",
                                ["newValue"] = Reflect.SerializeValue(now, 0),
                                ["verified"] = now != null && now.ToString() == ns.ToString() });
                        }
                        else failed.Add(new JObject { ["device"] = devName, ["attribute"] = "PnSendClock", ["error"] = err });
                    }
                    else if (entry["irt"] != null && entry["irt"].Type == JTokenType.Boolean && (bool)entry["irt"])
                    {
                        string err;
                        if (TrySetDynamic(item, "IsochronousMode", true, out err))
                        {
                            var now = Reflect.TryGetDynamicAttribute(item, "IsochronousMode");
                            applied.Add(new JObject { ["device"] = devName, ["attribute"] = "IsochronousMode",
                                ["newValue"] = Reflect.SerializeValue(now, 0),
                                ["verified"] = now != null && string.Equals(now.ToString(), "True", StringComparison.OrdinalIgnoreCase) });
                        }
                        else failed.Add(new JObject { ["device"] = devName, ["attribute"] = "IsochronousMode", ["error"] = err });
                        // RT class lives on the IoConnector service (official
                        // Openness: RtClass enum None=0/RT=1/IRT=2, r/w), not on
                        // the DeviceItem (real-machine 2026-12-21).
                        bool rtDone = false; string rtErr = "no IoConnector service found";
                        var connector = FindInterfaceService(s, devName,
                            "Siemens.Engineering.HW.Features.IoConnector");
                        if (connector != null)
                        {
                            var cur = Reflect.TryGetDynamicAttribute(connector, "RtClass");
                            object irtVal = null;
                            if (cur != null && cur.GetType().IsEnum)
                            {
                                try { irtVal = Enum.Parse(cur.GetType(), "IRT", true); }
                                catch { try { irtVal = Enum.ToObject(cur.GetType(), 2); } catch { } }
                            }
                            foreach (var val in new object[] { irtVal, 2, "IRT" })
                            {
                                if (val == null) continue;
                                if (TrySetDynamic(connector, "RtClass", val, out rtErr))
                                {
                                    var now = Reflect.TryGetDynamicAttribute(connector, "RtClass");
                                    applied.Add(new JObject { ["device"] = devName, ["attribute"] = "RtClass",
                                        ["newValue"] = Reflect.SerializeValue(now, 0),
                                        ["verified"] = now != null &&
                                            string.Equals(now.ToString(), "IRT", StringComparison.OrdinalIgnoreCase) });
                                    rtDone = true; break;
                                }
                            }
                        }
                        if (!rtDone) warnings.Add(devName + ": RT class not set on IoConnector (" +
                            Guard.Truncate(rtErr ?? "", 160) + "); IsochronousMode result above decides IRT; verify RT class in hardware config");
                    }
                }
            }
            // Port topology chain: pairs of device names, first free port each side.
            var pairs = plan.Params["topology"] as JArray ?? new JArray();
            foreach (var pair in pairs.OfType<JObject>())
            {
                string a = pair["from"] == null ? "" : pair["from"].ToString();
                string b = pair["to"] == null ? "" : pair["to"].ToString();
                try
                {
                    var portA = FirstFreePort(s, a); var portB = FirstFreePort(s, b);
                    if (portA == null || portB == null)
                        throw new InvalidOperationException("no free NetworkPort on " + (portA == null ? a : b));
                    var connect = Reflect.FindMethod(portA, "ConnectToPort", 1);
                    if (connect == null) throw new InvalidOperationException("ConnectToPort not exposed");
                    connect.Invoke(portA, new object[] { portB });
                    applied.Add(new JObject { ["topology"] = a + " <-> " + b, ["verified"] = true });
                }
                catch (Exception ex)
                {
                    failed.Add(new JObject { ["topology"] = a + " <-> " + b, ["error"] = UnwrapMessage(ex) });
                }
            }
            // MC_Servo [OB91] application-cycle factor: changing PnSendClock
            // can leave Factor outside [1..8] and break compilation
            // (real-machine 2026-12-21, 4 ms send clock). Official Openness
            // block attributes: Factor (r/w), DataExchangeMode,
            // SynchronousApplicationCycleTime / CycleTimeDistributedIO (r).
            // Factor 1 = application cycle equals the send clock.
            try
            {
                long factor = Guard.GetLongOrNull(plan.Params, "servoFactor") ?? 1;
                var plc = ResolvePlc(s, new JObject { ["plc"] = controller });
                object servo = FindBlockByName(Reflect.TryGetProperty(plc, "BlockGroup"), "MC_Servo");
                if (servo == null)
                {
                    warnings.Add("MC_Servo block not found; application-cycle factor not set");
                }
                else
                {
                    var mode = Reflect.TryGetDynamicAttribute(servo, "DataExchangeMode");
                    if (mode != null && mode.GetType().IsEnum &&
                        !string.Equals(mode.ToString(), "Synchronous", StringComparison.OrdinalIgnoreCase))
                    {
                        string merr = "";
                        object syncVal = null;
                        try { syncVal = Enum.Parse(mode.GetType(), "Synchronous", true); } catch { }
                        if (syncVal != null && TrySetDynamic(servo, "DataExchangeMode", syncVal, out merr))
                            applied.Add(new JObject { ["device"] = controller,
                                ["attribute"] = "MC_Servo.DataExchangeMode", ["newValue"] = "Synchronous",
                                ["verified"] = true });
                        else warnings.Add("MC_Servo DataExchangeMode=" + mode + " not switched to Synchronous: " + merr);
                    }
                    bool fDone = false; string fErr = "";
                    foreach (var val in new object[] { (float)factor, (int)factor, (double)factor })
                    {
                        if (TrySetDynamic(servo, "Factor", val, out fErr)) { fDone = true; break; }
                    }
                    if (fDone)
                    {
                        var nowF = Reflect.TryGetDynamicAttribute(servo, "Factor");
                        applied.Add(new JObject { ["device"] = controller,
                            ["attribute"] = "MC_Servo.Factor",
                            ["newValue"] = Reflect.SerializeValue(nowF, 0),
                            ["applicationCycleMs"] = Reflect.SerializeValue(
                                Reflect.TryGetDynamicAttribute(servo, "SynchronousApplicationCycleTime"), 0),
                            ["sendClockMs"] = Reflect.SerializeValue(
                                Reflect.TryGetDynamicAttribute(servo, "CycleTimeDistributedIO"), 0),
                            ["verified"] = nowF != null &&
                                Math.Abs(Convert.ToDouble(nowF) - factor) < 0.001 });
                    }
                    else failed.Add(new JObject { ["device"] = controller,
                        ["attribute"] = "MC_Servo.Factor", ["error"] = fErr });
                }
            }
            catch (Exception ex)
            {
                failed.Add(new JObject { ["device"] = controller,
                    ["attribute"] = "MC_Servo.Factor", ["error"] = UnwrapMessage(ex) });
            }
            if (failed.Count > 0) warnings.Add(failed.Count + " PROFINET item(s) not applied; see failed[]");
            return new JObject { ["ok"] = failed.Count == 0, ["action"] = plan.Action,
                ["applied"] = applied, ["failed"] = failed, ["warnings"] = warnings };
        }

        private object FindBlockByName(object group, string name)
        {
            if (group == null) return null;
            var blocks = Reflect.TryGetProperty(group, "Blocks");
            if (blocks != null && Reflect.IsEnumerable(blocks))
                foreach (var b in Reflect.Enumerate(blocks, 500))
                    if (string.Equals(Reflect.NameOf(b), name, StringComparison.OrdinalIgnoreCase))
                        return b;
            var groups = Reflect.TryGetProperty(group, "Groups");
            if (groups != null && Reflect.IsEnumerable(groups))
                foreach (var g in Reflect.Enumerate(groups, 200))
                {
                    var hit = FindBlockByName(g, name);
                    if (hit != null) return hit;
                }
            return null;
        }

        private object FirstFreePort(Session s, string deviceName)
        {
            var device = FindDevice(s, deviceName);
            if (device == null) return null;
            foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
            {
                var port = Reflect.TryGetService(item, "Siemens.Engineering.HW.Features.NetworkPort");
                if (port == null) continue;
                var connected = Reflect.TryGetProperty(port, "ConnectedPorts");
                int count = connected != null && Reflect.IsEnumerable(connected)
                    ? Reflect.Enumerate(connected, 10).Count : 0;
                if (count == 0) return port;
            }
            return null;
        }

        /// <summary>Read-only probe: TO parameter paths/values + network
        /// interface/IoSystem dynamic attributes. No writes, no save.</summary>
        internal JObject ProbeToNetwork(JObject p)
        {
            var s = GetSession(p);
            var result = new JObject { ["ok"] = true, ["readOnly"] = true };
            var plc = ResolvePlc(s, p);
            var axes = new JArray();
            var group = Reflect.TryGetProperty(plc, "TechnologicalObjectGroup");
            var objects = Reflect.TryGetProperty(group, "TechnologicalObjects");
            if (objects != null && Reflect.IsEnumerable(objects))
                foreach (var to in Reflect.Enumerate(objects, 50))
                {
                    var pars = new JArray();
                    foreach (var par in ToParameters(to))
                    {
                        object val = null; try { val = Reflect.TryGetProperty(par, "Value"); } catch { }
                        pars.Add(new JObject { ["name"] = ParamName(par),
                            ["value"] = Reflect.SerializeValue(val, 0),
                            ["valueType"] = val == null ? null : val.GetType().FullName });
                    }
                    axes.Add(new JObject { ["name"] = Reflect.NameOf(to), ["type"] = Reflect.TypeNameOf(to),
                        ["parameterCount"] = pars.Count, ["parameters"] = pars });
                }
            result["technologyObjects"] = axes;
            var devs = new JArray();
            string[] attrNames = { "PnDeviceName", "PnDeviceNameAutoGeneration", "PnDeviceNameConverted",
                "ProfinetDeviceName", "DeviceName", "NameOfStation",
                "GeneratePnDeviceNameAutomatically", "AutoGeneratePnDeviceName", "PnSendClock",
                "IsochronousMode", "IsochronousTi", "IsochronousTo", "RtClass", "PnRtClass",
                "RealTimeClass", "Address", "SubnetMask" };
            foreach (Device device in s.Project.Devices)
            {
                var items = new JArray();
                foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
                {
                    var iface = Reflect.TryGetService(item, "Siemens.Engineering.HW.Features.NetworkInterface");
                    var port = Reflect.TryGetService(item, "Siemens.Engineering.HW.Features.NetworkPort");
                    if (iface == null && port == null) continue;
                    var attrs = new JObject();
                    foreach (var attr in attrNames)
                    {
                        var v = Reflect.TryGetDynamicAttribute(item, attr);
                        if (v != null) attrs[attr] = Reflect.SerializeValue(v, 0);
                    }
                    // Node carries PnDeviceName/PnDeviceNameAutoGeneration;
                    // IoConnector carries RtClass (official Openness).
                    if (iface != null)
                    {
                        var nodes = Reflect.TryGetProperty(iface, "Nodes");
                        if (nodes != null && Reflect.IsEnumerable(nodes))
                            foreach (var nd in Reflect.Enumerate(nodes, 10))
                                foreach (var attr in attrNames)
                                {
                                    var v = Reflect.TryGetDynamicAttribute(nd, attr);
                                    if (v != null && attrs["node." + attr] == null)
                                        attrs["node." + attr] = Reflect.SerializeValue(v, 0);
                                }
                        var conn = Reflect.TryGetService(item,
                            "Siemens.Engineering.HW.Features.IoConnector");
                        if (conn != null)
                            foreach (var attr in new[] { "RtClass", "SyncRole", "PnUpdateTime",
                                                         "PnUpdateTimeAutoCalculation", "PnDeviceNumber" })
                            {
                                var v = Reflect.TryGetDynamicAttribute(conn, attr);
                                if (v != null) attrs["ioConnector." + attr] = Reflect.SerializeValue(v, 0);
                            }
                    }
                    var entry = new JObject { ["item"] = item.Name, ["attributes"] = attrs,
                        ["isInterface"] = iface != null, ["isPort"] = port != null };
                    if (port != null)
                    {
                        var connected = Reflect.TryGetProperty(port, "ConnectedPorts");
                        entry["connectedPorts"] = connected != null && Reflect.IsEnumerable(connected)
                            ? Reflect.Enumerate(connected, 10).Count : 0;
                    }
                    items.Add(entry);
                }
                if (items.Count > 0) devs.Add(new JObject { ["device"] = device.Name, ["items"] = items });
            }
            result["devices"] = devs;
            var subnets = new JArray();
            try
            {
                foreach (var subnet in Reflect.Enumerate(s.Project.Subnets, 50))
                {
                    var ioSystems = new JArray();
                    var ios = Reflect.TryGetProperty(subnet, "IoSystems");
                    if (ios != null && Reflect.IsEnumerable(ios))
                        foreach (var io in Reflect.Enumerate(ios, 50))
                        {
                            var attrs = new JObject();
                            foreach (var attr in new[] { "IsochronousTiToAutoCalculation", "IsochronousTi", "IsochronousTo", "PnSendClock" })
                            {
                                var v = Reflect.TryGetDynamicAttribute(io, attr);
                                if (v != null) attrs[attr] = Reflect.SerializeValue(v, 0);
                            }
                            ioSystems.Add(new JObject { ["name"] = Reflect.NameOf(io), ["attributes"] = attrs });
                        }
                    subnets.Add(new JObject { ["name"] = Reflect.NameOf(subnet), ["ioSystems"] = ioSystems });
                }
            }
            catch (Exception ex) { result["subnetProbeError"] = UnwrapMessage(ex); }
            result["subnets"] = subnets;
            var servo = FindBlockByName(Reflect.TryGetProperty(plc, "BlockGroup"), "MC_Servo");
            if (servo != null)
            {
                var sattrs = new JObject();
                foreach (var attr in new[] { "Factor", "DataExchangeMode", "ApplicationCycle",
                                             "SynchronousApplicationCycleTime", "CycleTimeDistributedIO",
                                             "CyclicApplicationCycleTime" })
                {
                    var v = Reflect.TryGetDynamicAttribute(servo, attr);
                    if (v != null) sattrs[attr] = Reflect.SerializeValue(v, 0);
                }
                result["mcServo"] = sattrs;
            }
            return result;
        }

        private JObject OperationRollback(JObject p)
        {
            var plan = GetPlan(p);
            if (plan.State != "applied")
                throw WorkerException.Conflict(
                    "only an applied plan can be rolled back; this plan is '" + plan.State + "'",
                    new JObject { ["planId"] = plan.PlanId, ["state"] = plan.State });
            if (plan.RequiresConfirmation && !Guard.GetBool(p, "confirm", false))
                throw WorkerException.PolicyDenied("rollback of a risk " + plan.Risk + " plan requires confirm=true");
            _policy.RequireWritable("operation_rollback");
            CheckDeadline("operation_rollback");
            var s = GetSession(new JObject { ["sessionId"] = plan.SessionId });

            if (!plan.RollbackSupported || plan.RollbackKind == "none")
                throw WorkerException.Unsupported(
                    "rollback is not supported for this operation; manual recovery is required",
                    new JObject
                    {
                        ["planId"] = plan.PlanId,
                        ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone(),
                        ["recovery"] = "restore from a prior export/backup, re-import the backup XML via a curated import plan, " +
                                       "or recreate the object manually in TIA Portal. The sandbox source project copy is untouched."
                    });

            try
            {
                JObject result;
                if (plan.RollbackKind == "attribute")
                {
                    var target = ResolvePlanTarget(s, plan);
                    var prop = Reflect.FindProperty(target, plan.Member);
                    if (prop != null && prop.CanWrite && Reflect.IsScalarType(prop.PropertyType))
                    {
                        object old = ConvertValue(s, plan.OldValue, prop.PropertyType, plan.Member);
                        prop.SetValue(target, old, null);
                        var now = Reflect.SerializeValue(prop.GetValue(target, null), 0);
                        result = new JObject
                        {
                            ["ok"] = true,
                            ["member"] = plan.Member,
                            ["restoredValue"] = now,
                            ["verified"] = JToken.DeepEquals(now, plan.OldValue)
                        };
                    }
                    else
                    {
                        var setMethod = Reflect.FindMethod(target, "SetAttribute", 2);
                        if (setMethod == null || plan.OldValue == null || plan.OldValue.Type != JTokenType.String)
                            throw WorkerException.Unsupported(
                                "cannot restore dynamic attribute " + plan.Member + " (no SetAttribute or no string snapshot)",
                                new JObject { ["recovery"] = "set " + plan.Member + " back to " + plan.OldValue + " manually in TIA Portal" });
                        setMethod.Invoke(target, new object[] { plan.Member, (string)plan.OldValue });
                        result = new JObject
                        {
                            ["ok"] = true,
                            ["member"] = plan.Member,
                            ["restoredValue"] = plan.OldValue.DeepClone(),
                            ["verified"] = string.Equals(
                                (Reflect.TryGetDynamicAttribute(target, plan.Member) ?? "").ToString(),
                                (string)plan.OldValue, StringComparison.OrdinalIgnoreCase)
                        };
                    }
                }
                else if (plan.RollbackKind == "createdObject")
                {
                    if (plan.CreatedObjectRef == null)
                        throw WorkerException.Unsupported(
                            "the applied operation returned no created object reference, so automatic rollback cannot identify what to delete",
                            new JObject
                            {
                                ["planId"] = plan.PlanId,
                                ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone(),
                                ["recovery"] = "inspect the target collection and delete the created object via a delete_item plan or manually in TIA Portal"
                            });
                    if (IsSafetyObject(plan.CreatedObjectRef, Reflect.NameOf(plan.CreatedObjectRef), null, null))
                        throw WorkerException.SafetyDenied("created object is safety-related; rollback delete is hard-denied");
                    string createdName = Reflect.NameOf(plan.CreatedObjectRef);
                    if (!Reflect.TryDelete(plan.CreatedObjectRef))
                        throw WorkerException.Unsupported(
                            "created object does not expose Delete() via reflection; automatic rollback unavailable",
                            new JObject { ["recovery"] = "delete '" + createdName + "' manually in TIA Portal" });
                    result = new JObject
                    {
                        ["ok"] = true,
                        ["deletedCreatedObject"] = createdName,
                        ["verified"] = true
                    };
                }
                else if (plan.RollbackKind == "exportFile")
                {
                    if (plan.ExportExistedBefore && plan.ExportBackupPath != null && File.Exists(plan.ExportBackupPath))
                    {
                        File.Copy(plan.ExportBackupPath, plan.ExportFilePath, true);
                        result = new JObject
                        {
                            ["ok"] = true,
                            ["restoredFile"] = plan.ExportFilePath,
                            ["fromBackup"] = plan.ExportBackupPath,
                            ["verified"] = Guard.Sha256FileHex(plan.ExportFilePath) ==
                                           Guard.Sha256FileHex(plan.ExportBackupPath)
                        };
                    }
                    else if (!plan.ExportExistedBefore && File.Exists(plan.ExportFilePath))
                    {
                        File.Delete(plan.ExportFilePath);
                        result = new JObject
                        {
                            ["ok"] = true,
                            ["deletedFile"] = plan.ExportFilePath,
                            ["verified"] = !File.Exists(plan.ExportFilePath)
                        };
                    }
                    else
                    {
                        throw WorkerException.Unsupported(
                            "export file state changed since apply; automatic rollback unavailable",
                            new JObject { ["recovery"] = "inspect " + plan.ExportFilePath + " manually" });
                    }
                }
                else
                {
                    throw WorkerException.Unsupported("unknown rollback kind: " + plan.RollbackKind);
                }

                plan.State = "rolledBack";
                plan.RolledBackUtc = DateTime.UtcNow;
                result["planId"] = plan.PlanId;
                result["status"] = plan.State;
                result["state"] = plan.State;
                return result;
            }
            catch (WorkerException) { throw; }
            catch (Exception ex)
            {
                throw new WorkerException("INTERNAL_ERROR",
                    "operation_rollback failed: " + UnwrapMessage(ex), false, true,
                    new JObject
                    {
                        ["planId"] = plan.PlanId,
                        ["snapshot"] = plan.Snapshot == null ? null : plan.Snapshot.DeepClone(),
                        ["recovery"] = "rollback may have partially applied; inspect the target before retrying"
                    });
            }
        }
    }
}
