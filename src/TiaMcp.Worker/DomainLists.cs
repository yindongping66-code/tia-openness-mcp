using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Siemens.Engineering.HW;
using Siemens.Engineering.SW;

namespace TiaMcp.Worker
{
    /// <summary>
    /// project_context and the domain lists (hardware, networks, technology
    /// objects, drives, HMI, libraries). Built on the known V20 object model
    /// plus conservative reflection traversal: members that are not present on
    /// the running V20 build become structured gap items instead of crashes or
    /// invented API. All lists are read-only (R0; safety objects flagged R4),
    /// paginated, and traversal-bounded.
    /// </summary>
    internal sealed partial class WorkerHost
    {
        private const int DomainTraversalCap = 5000;

        private static JObject DomainItem(string name, string type, JArray path, string domain,
            JObject attributes, bool safety)
        {
            return new JObject
            {
                ["name"] = name,
                ["type"] = type,
                ["path"] = path,
                ["domain"] = safety ? "safety" : domain,
                ["risk"] = safety ? "R4" : "R0",
                ["safety"] = safety,
                ["attributes"] = attributes ?? new JObject()
            };
        }

        private static JObject GapItem(string domain, string gap, string detail)
        {
            return new JObject
            {
                ["name"] = null,
                ["type"] = null,
                ["path"] = new JArray("Project"),
                ["domain"] = domain,
                ["risk"] = "R0",
                ["safety"] = false,
                ["gap"] = gap,
                ["detail"] = detail,
                ["attributes"] = new JObject()
            };
        }

        private JObject ListDomain(JObject p, string domain)
        {
            var s = GetSession(p);
            var gaps = new JArray();
            var warnings = new JArray();
            List<JObject> items;
            switch (domain)
            {
                case "hardware": items = CollectHardware(s, p, gaps, warnings); break;
                case "network": items = CollectNetworks(s, gaps, warnings); break;
                case "technology": items = CollectTechnologyObjects(s, p, gaps, warnings); break;
                case "drive": items = CollectDrives(s, gaps, warnings); break;
                case "hmi": items = CollectHmi(s, gaps, warnings); break;
                case "library": items = CollectLibraries(s, gaps, warnings); break;
                default: throw WorkerException.Validation("unknown domain list: " + domain);
            }

            var result = new JObject
            {
                ["sessionId"] = s.Id,
                ["domain"] = domain,
                ["gaps"] = gaps,
                ["warnings"] = warnings
            };
            var page = Guard.Page(items, p, result, 200, 2000);
            result["items"] = page;
            return result;
        }

        // ---------------------------------------------------------------- hardware

        private List<JObject> CollectHardware(Session s, JObject p, JArray gaps, JArray warnings)
        {
            string plcFilter = Guard.GetString(p, "plc", false);
            var items = new List<JObject>();
            foreach (Device device in s.Project.Devices)
            {
                if (!string.IsNullOrWhiteSpace(plcFilter))
                {
                    var plcs = GetPlcsOfDevice(device);
                    if (!plcs.Any(x => string.Equals(x.Name, plcFilter, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                var devicePath = new JArray("Project", "Devices[" + device.Name + "]");
                items.Add(DomainItem(device.Name, device.GetType().FullName, devicePath, "hardware",
                    HardwareAttributes(device), IsSafetyObject(device, device.Name, null, null)));
                CollectDeviceItems(device.DeviceItems, devicePath, items, 0);
                if (items.Count >= DomainTraversalCap)
                {
                    warnings.Add("hardware traversal capped at " + DomainTraversalCap + " items");
                    break;
                }
            }
            if (items.Count == 0)
                gaps.Add(GapItem("hardware", "no-devices",
                    "project contains no devices" + (plcFilter != null ? " for PLC filter '" + plcFilter + "'" : "")));
            return items;
        }

        private void CollectDeviceItems(IEnumerable<DeviceItem> deviceItems, JArray parentPath,
            List<JObject> items, int depth)
        {
            if (depth > 10 || items.Count >= DomainTraversalCap) return;
            foreach (DeviceItem item in deviceItems)
            {
                var path = (JArray)parentPath.DeepClone();
                path.Add("DeviceItems[" + item.Name + "]");
                var attrs = HardwareAttributes(item);
                var plc = TryPlcOfItem(item);
                if (plc != null) attrs["plcSoftware"] = plc.Name;
                items.Add(DomainItem(item.Name, item.GetType().FullName, path, "hardware",
                    attrs, IsSafetyObject(item, item.Name, null, null)));
                CollectDeviceItems(item.DeviceItems, path, items, depth + 1);
            }
        }

        private static PlcSoftware TryPlcOfItem(DeviceItem item)
        {
            try
            {
                var sc = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                return sc == null ? null : sc.Software as PlcSoftware;
            }
            catch { return null; }
        }

        private static JObject HardwareAttributes(object obj)
        {
            var attrs = Reflect.ScalarAttributes(obj, 15);
            foreach (var candidate in new[]
                     { "TypeIdentifier", "ArticleNumber", "FirmwareVersion", "PositionNumber", "SlotNumber" })
            {
                var v = Reflect.TryGetDynamicAttribute(obj, candidate);
                if (v != null && attrs[candidate] == null)
                    attrs[candidate] = Reflect.SerializeValue(v, 0);
            }
            return attrs;
        }

        // ---------------------------------------------------------------- networks

        private List<JObject> CollectNetworks(Session s, JArray gaps, JArray warnings)
        {
            var items = new List<JObject>();

            // Subnets via reflection: Project.Subnets is not assumed; absence is a gap.
            var subnets = Reflect.TryGetProperty(s.Project, "Subnets");
            if (subnets == null || !Reflect.IsEnumerable(subnets))
            {
                gaps.Add(GapItem("network", "subnets-not-exposed",
                    "Project.Subnets was not found via reflection on this V20 build; subnet list is a structured gap"));
            }
            else
            {
                foreach (var subnet in Reflect.Enumerate(subnets, DomainTraversalCap))
                {
                    string name = Reflect.NameOf(subnet);
                    var path = new JArray("Project", "Subnets[" + (name ?? "#") + "]");
                    items.Add(DomainItem(name, Reflect.TypeNameOf(subnet), path, "network",
                        Reflect.ScalarAttributes(subnet, 15),
                        IsSafetyObject(subnet, name, null, null)));
                    CollectNamedChildren(subnet, path, "network", items,
                        new[] { "Nodes", "IoSystems", "IoSystem" }, 0);
                }
            }

            // Network interfaces on device items via service lookup by type name.
            int interfacesFound = 0;
            foreach (Device device in s.Project.Devices)
            {
                foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
                {
                    if (items.Count >= DomainTraversalCap) break;
                    var iface = Reflect.TryGetService(item,
                        "Siemens.Engineering.HW.Features.NetworkInterface");
                    if (iface == null) continue;
                    interfacesFound++;
                    var path = new JArray("Project", "Devices[" + device.Name + "]",
                        "DeviceItems[" + item.Name + "]");
                    var attrs = Reflect.ScalarAttributes(iface, 15);
                    attrs["deviceItem"] = item.Name;
                    items.Add(DomainItem(Reflect.NameOf(iface) ?? item.Name,
                        Reflect.TypeNameOf(iface), path, "network", attrs, false));
                    CollectNamedChildren(iface, path, "network", items,
                        new[] { "Nodes", "IoConnectors" }, 0);
                }
            }
            if (interfacesFound == 0)
                gaps.Add(GapItem("network", "network-interfaces-not-exposed",
                    "no DeviceItem exposed a NetworkInterface service via reflection; node/IP/IO-connector detail is a structured gap"));
            if (items.Count == 0 && gaps.Count == 0)
                gaps.Add(GapItem("network", "no-network-objects", "no subnets or network interfaces found"));
            return items;
        }

        /// <summary>Enumerate named child collections (Nodes, IoSystems, ...) recursively with caps.</summary>
        private void CollectNamedChildren(object parent, JArray parentPath, string domain,
            List<JObject> items, string[] collectionNames, int depth)
        {
            if (depth > 4 || items.Count >= DomainTraversalCap) return;
            foreach (var collectionName in collectionNames)
            {
                var collection = Reflect.TryGetProperty(parent, collectionName);
                if (collection == null) continue;
                if (!Reflect.IsEnumerable(collection))
                {
                    // Single child object (e.g. IoSystem).
                    string childName = Reflect.NameOf(collection);
                    var childPath = (JArray)parentPath.DeepClone();
                    childPath.Add(collectionName);
                    items.Add(DomainItem(childName, Reflect.TypeNameOf(collection), childPath, domain,
                        NetworkAttributes(collection),
                        IsSafetyObject(collection, childName, null, null)));
                    CollectNamedChildren(collection, childPath, domain, items, collectionNames, depth + 1);
                    continue;
                }
                var children = Reflect.Enumerate(collection, DomainTraversalCap);
                for (int i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    string childName = Reflect.NameOf(child);
                    var childPath = (JArray)parentPath.DeepClone();
                    childPath.Add(childName != null
                        ? collectionName + "[" + childName + "]"
                        : collectionName + "[#" + i + "]");
                    items.Add(DomainItem(childName, Reflect.TypeNameOf(child), childPath, domain,
                        NetworkAttributes(child),
                        IsSafetyObject(child, childName, null, null)));
                    CollectNamedChildren(child, childPath, domain, items, collectionNames, depth + 1);
                    if (items.Count >= DomainTraversalCap) return;
                }
            }
        }

        private static JObject NetworkAttributes(object obj)
        {
            var attrs = Reflect.ScalarAttributes(obj, 15);
            foreach (var candidate in new[] { "Address", "SubnetMask", "RouterAddress", "TypeIdentifier" })
            {
                var v = Reflect.TryGetDynamicAttribute(obj, candidate);
                if (v != null && attrs[candidate] == null)
                    attrs[candidate] = Reflect.SerializeValue(v, 0);
            }
            return attrs;
        }

        // ---------------------------------------------------------------- technology objects

        private List<JObject> CollectTechnologyObjects(Session s, JObject p, JArray gaps, JArray warnings)
        {
            var items = new List<JObject>();
            var plcs = new List<PlcSoftware>();
            if (!string.IsNullOrWhiteSpace(Guard.GetString(p, "plc", false)))
                plcs.Add(ResolvePlc(s, p));
            else
                plcs.AddRange(GetPlcs(s));
            if (plcs.Count == 0)
            {
                gaps.Add(GapItem("technology", "no-plc", "project contains no PLC software"));
                return items;
            }
            foreach (var plc in plcs)
            {
                int before = items.Count;
                var visited = new HashSet<object>();
                CollectTechnological(plc, plc.Name, items, visited, 0);
                if (items.Count == before)
                    gaps.Add(GapItem("technology", "technology-objects-not-exposed",
                        "no Technological* composition with named objects was found on PLC " + plc.Name +
                        " via reflection; TO list is a structured gap on this build"));
            }
            return items;
        }

        private void CollectTechnological(object obj, string plcName, List<JObject> items,
            HashSet<object> visited, int depth)
        {
            if (obj == null || depth > 4 || items.Count >= DomainTraversalCap) return;
            if (!visited.Add(obj)) return;

            if (Reflect.IsEnumerable(obj))
            {
                foreach (var child in Reflect.Enumerate(obj, DomainTraversalCap))
                {
                    string typeName = Reflect.TypeNameOf(child) ?? "";
                    string name = Reflect.NameOf(child);
                    if (name != null && typeName.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        items.Add(DomainItem(name, typeName,
                            new JArray("Project", "PlcSoftware[" + plcName + "]", "TechnologyObjects[" + name + "]"),
                            "technology", Reflect.ScalarAttributes(child, 15),
                            IsSafetyObject(child, name, null, null)));
                    }
                    CollectTechnological(child, plcName, items, visited, depth + 1);
                }
                return;
            }

            foreach (var prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0 || !prop.CanRead) continue;
                if (prop.Name.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) < 0 &&
                    depth > 0 && prop.Name != "Groups" && prop.Name != "Items")
                    continue;
                if (depth == 0 && prop.Name.IndexOf("Technolog", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                object value = null;
                try { value = prop.GetValue(obj, null); } catch { continue; }
                if (value != null) CollectTechnological(value, plcName, items, visited, depth + 1);
            }
        }

        // ---------------------------------------------------------------- drives

        private List<JObject> CollectDrives(Session s, JArray gaps, JArray warnings)
        {
            var items = new List<JObject>();
            foreach (Device device in s.Project.Devices)
            {
                var devicePath = new JArray("Project", "Devices[" + device.Name + "]");
                if (LooksLikeDrive(device.Name, device.GetType().FullName, HardwareAttributes(device)))
                {
                    items.Add(DomainItem(device.Name, device.GetType().FullName, devicePath, "drive",
                        HardwareAttributes(device), false));
                }
                foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
                {
                    if (items.Count >= DomainTraversalCap) break;
                    string softwareType = null;
                    try
                    {
                        var sc = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                        if (sc != null && sc.Software != null) softwareType = sc.Software.GetType().FullName;
                    }
                    catch { }
                    var attrs = HardwareAttributes(item);
                    if (LooksLikeDrive(item.Name, (item.GetType().FullName ?? "") + " " + (softwareType ?? ""), attrs))
                    {
                        var path = (JArray)devicePath.DeepClone();
                        path.Add("DeviceItems[" + item.Name + "]");
                        if (softwareType != null) attrs["softwareType"] = softwareType;
                        items.Add(DomainItem(item.Name, item.GetType().FullName, path, "drive", attrs, false));
                    }
                }
            }
            if (items.Count == 0)
                gaps.Add(GapItem("drive", "no-drive-objects-exposed",
                    "no drive devices/items were identified through core Openness; Startdrive commissioning objects " +
                    "may not be exposed by the core API and are reported as a gap rather than invented"));
            else
                warnings.Add("drive identification is heuristic (name/type/TypeIdentifier); commissioning parameters may require Startdrive and are not claimed here");
            return items;
        }

        private static bool LooksLikeDrive(string name, string typeInfo, JObject attrs)
        {
            string haystack = ((name ?? "") + " " + (typeInfo ?? "") + " " +
                               (attrs == null ? "" : attrs.ToString())).ToLowerInvariant();
            foreach (var marker in new[]
                     { "sinamics", "drive", "g120", "g130", "g150", "s120", "s210", "v90", "v20 drive", "cu240", "cu250", "cu310", "cu320" })
            {
                if (haystack.Contains(marker)) return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- HMI

        private List<JObject> CollectHmi(Session s, JArray gaps, JArray warnings)
        {
            var items = new List<JObject>();
            foreach (Device device in s.Project.Devices)
            {
                var devicePath = new JArray("Project", "Devices[" + device.Name + "]");
                bool deviceIsHmi = LooksLikeHmi(device.Name, device.GetType().FullName);
                foreach (DeviceItem item in AllDeviceItems(device.DeviceItems))
                {
                    if (items.Count >= DomainTraversalCap) break;
                    object software = null;
                    string softwareType = null;
                    try
                    {
                        var sc = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                        if (sc != null) software = sc.Software;
                        if (software != null) softwareType = software.GetType().FullName;
                    }
                    catch { }
                    if (!deviceIsHmi && !LooksLikeHmi(item.Name, (item.GetType().FullName ?? "") + " " + (softwareType ?? "")))
                        continue;
                    var path = (JArray)devicePath.DeepClone();
                    path.Add("DeviceItems[" + item.Name + "]");
                    var attrs = HardwareAttributes(item);
                    if (softwareType != null) attrs["softwareType"] = softwareType;
                    if (software != null && Reflect.NameOf(software) != null)
                        attrs["softwareName"] = Reflect.NameOf(software);
                    items.Add(DomainItem(item.Name, item.GetType().FullName, path, "hmi", attrs, false));
                    if (software != null)
                        CollectNamedChildren(software, path, "hmi", items,
                            new[] { "ScreenGroup", "Screens", "TagGroup", "Tags" }, 0);
                }
                if (deviceIsHmi && items.All(x => ((JArray)x["path"])[1].ToString() != "Devices[" + device.Name + "]"))
                {
                    items.Add(DomainItem(device.Name, device.GetType().FullName, devicePath, "hmi",
                        HardwareAttributes(device), false));
                }
            }
            if (items.Count == 0)
                gaps.Add(GapItem("hmi", "no-hmi-objects-exposed",
                    "no HMI devices/software were identified through core Openness; WinCC screen/tag detail " +
                    "beyond what reflection exposes is a structured gap"));
            return items;
        }

        private static bool LooksLikeHmi(string name, string typeInfo)
        {
            string haystack = ((name ?? "") + " " + (typeInfo ?? "")).ToLowerInvariant();
            foreach (var marker in new[] { "hmi", "wincc", "panel", "ktp", "tp700", "tp900", "tp1200", "comfort" })
            {
                if (haystack.Contains(marker)) return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- libraries

        private List<JObject> CollectLibraries(Session s, JArray gaps, JArray warnings)
        {
            var items = new List<JObject>();
            var visited = new HashSet<object>();

            object projectLibrary = Reflect.TryGetProperty(s.Project, "ProjectLibrary") ??
                                    Reflect.TryGetProperty(s.Project, "Library");
            if (projectLibrary == null)
            {
                gaps.Add(GapItem("library", "project-library-not-exposed",
                    "Project.ProjectLibrary/Library was not found via reflection on this V20 build"));
            }
            else
            {
                string name = Reflect.NameOf(projectLibrary) ?? "ProjectLibrary";
                var path = new JArray("Project", "ProjectLibrary");
                items.Add(DomainItem(name, Reflect.TypeNameOf(projectLibrary), path, "library",
                    Reflect.ScalarAttributes(projectLibrary, 15), false));
                CollectLibraryChildren(projectLibrary, path, items, visited, 0);
            }

            if (_tia != null)
            {
                var globalLibraries = Reflect.TryGetProperty(_tia, "GlobalLibraries");
                if (globalLibraries != null && Reflect.IsEnumerable(globalLibraries))
                {
                    foreach (var library in Reflect.Enumerate(globalLibraries, 100))
                    {
                        string name = Reflect.NameOf(library);
                        var path = new JArray("TiaPortal", "GlobalLibraries[" + (name ?? "#") + "]");
                        items.Add(DomainItem(name, Reflect.TypeNameOf(library), path, "library",
                            Reflect.ScalarAttributes(library, 15), false));
                        CollectLibraryChildren(library, path, items, visited, 0);
                    }
                }
                else
                {
                    gaps.Add(GapItem("library", "global-libraries-not-exposed",
                        "TiaPortal.GlobalLibraries was not found via reflection on this V20 build"));
                }
            }
            else
            {
                warnings.Add("TIA instance is not running yet; global libraries were not enumerated");
            }
            return items;
        }

        private void CollectLibraryChildren(object parent, JArray parentPath, List<JObject> items,
            HashSet<object> visited, int depth)
        {
            if (parent == null || depth > 4 || items.Count >= DomainTraversalCap) return;
            if (!visited.Add(parent)) return;
            foreach (var collectionName in new[] { "Types", "Folders", "MasterCopies", "Items", "Versions" })
            {
                var collection = Reflect.TryGetProperty(parent, collectionName);
                if (collection == null || !Reflect.IsEnumerable(collection)) continue;
                var children = Reflect.Enumerate(collection, DomainTraversalCap);
                for (int i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    string name = Reflect.NameOf(child);
                    var path = (JArray)parentPath.DeepClone();
                    path.Add(name != null ? collectionName + "[" + name + "]" : collectionName + "[#" + i + "]");
                    items.Add(DomainItem(name, Reflect.TypeNameOf(child), path, "library",
                        Reflect.ScalarAttributes(child, 10),
                        IsSafetyObject(child, name, null, null)));
                    CollectLibraryChildren(child, path, items, visited, depth + 1);
                    if (items.Count >= DomainTraversalCap) return;
                }
            }
        }

        // ---------------------------------------------------------------- project_context

        private JObject ProjectContext(JObject p)
        {
            var s = GetSession(p);
            var info = ProjectInfo(p);
            var gaps = new JArray();
            var warnings = new JArray();

            var plcSummaries = new JArray();
            foreach (var plc in GetPlcs(s))
            {
                int tagCount = 0;
                foreach (var kv in AllTagTables(plc.TagTableGroup, ""))
                    tagCount += kv.Value.Tags.Count;
                plcSummaries.Add(new JObject
                {
                    ["name"] = plc.Name,
                    ["blockCount"] = CountBlocks(plc.BlockGroup),
                    ["tagTableCount"] = CountTagTables(plc.TagTableGroup),
                    ["tagCount"] = tagCount,
                    ["typeCount"] = CountTypes(plc.TypeGroup)
                });
            }

            var domains = new JObject();
            foreach (var domain in new[] { "hardware", "network", "technology", "drive", "hmi", "library" })
            {
                var domainGaps = new JArray();
                var domainWarnings = new JArray();
                List<JObject> items;
                switch (domain)
                {
                    case "hardware": items = CollectHardware(s, new JObject(), domainGaps, domainWarnings); break;
                    case "network": items = CollectNetworks(s, domainGaps, domainWarnings); break;
                    case "technology": items = CollectTechnologyObjects(s, new JObject(), domainGaps, domainWarnings); break;
                    case "drive": items = CollectDrives(s, domainGaps, domainWarnings); break;
                    case "hmi": items = CollectHmi(s, domainGaps, domainWarnings); break;
                    default: items = CollectLibraries(s, domainGaps, domainWarnings); break;
                }
                domains[domain] = new JObject
                {
                    ["count"] = items.Count,
                    ["safetyCount"] = items.Count(x => x["safety"] != null && (bool)x["safety"]),
                    ["gaps"] = domainGaps
                };
                foreach (var g in domainGaps) gaps.Add(g.DeepClone());
                foreach (var w in domainWarnings) warnings.Add(w.DeepClone());
            }

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = s.Id,
                ["project"] = info,
                ["plcs"] = plcSummaries,
                ["domains"] = domains,
                ["policy"] = _policy.ToJson(),
                ["gaps"] = gaps,
                ["warnings"] = warnings,
                ["note"] = "counts only; use list_* / object_browse for paginated detail. Gap items mean the member was not exposed via reflection on this build, not that the domain is empty."
            };
        }
    }
}
