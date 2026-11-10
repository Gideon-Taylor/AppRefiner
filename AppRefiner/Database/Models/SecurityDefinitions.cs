using System.Data;

namespace AppRefiner.Database.Models
{
    /// <summary>A role (PSROLEDEFN) and its permission lists (PSROLECLASS). Members (PSROLEUSER) are data, not definition.</summary>
    public sealed class RoleDefinition
    {
        public string RoleName { get; init; } = string.Empty;
        public string RoleType { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string LongDescription { get; init; } = string.Empty;
        public string AllowNotify { get; init; } = string.Empty;
        public string AllowLookup { get; init; } = string.Empty;
        public List<string> PermissionLists { get; } = new();

        /// <summary>Null if <paramref name="defn"/> has no row.</summary>
        public static RoleDefinition? Assemble(DataTable defn, DataTable classes)
        {
            if (defn.Rows.Count == 0) return null;
            DataRow r = defn.Rows[0];
            var role = new RoleDefinition
            {
                RoleName = DbValue.Text(r, "ROLENAME"),
                RoleType = DbValue.Text(r, "ROLETYPE"),
                Description = DbValue.Text(r, "DESCR"),
                LongDescription = DbValue.LongText(r, "DESCRLONG"),
                AllowNotify = DbValue.Text(r, "ALLOWNOTIFY"),
                AllowLookup = DbValue.Text(r, "ALLOWLOOKUP"),
            };
            foreach (DataRow row in classes.Rows)
            {
                string classId = DbValue.Text(row, "CLASSID");
                if (classId.Length > 0 && !role.PermissionLists.Contains(classId)) role.PermissionLists.Add(classId);
            }
            role.PermissionLists.Sort(StringComparer.Ordinal);
            return role;
        }
    }

    /// <summary>
    /// A permission list: PSCLASSDEFN, menu/component/page and web library access (PSAUTHITEM),
    /// service operations (PSAUTHWS) and component interface methods (PSAUTHBUSCOMP).
    /// </summary>
    public sealed class PermissionListDefinition
    {
        public string ClassId { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string LongDescription { get; init; } = string.Empty;
        public int TimeoutMinutes { get; init; }
        public string DefaultNavigatorHomepage { get; init; } = string.Empty;
        public int StartAppServer { get; init; }
        public int AllowPasswordEmail { get; init; }
        /// <summary>PSAUTHITEM rows. Web library rows have the WEBLIB_ record in MENUNAME, the field in BARNAME, the event in BARITEMNAME and the function in PNLITEMNAME.</summary>
        public List<AuthItem> Items { get; } = new();
        public List<(string Operation, int AuthorizedActions)> ServiceOperations { get; } = new();
        public List<(string ComponentInterface, string Method, int AuthorizedActions)> ComponentInterfaces { get; } = new();

        /// <summary>Null if <paramref name="defn"/> has no row.</summary>
        public static PermissionListDefinition? Assemble(DataTable defn, DataTable items, DataTable serviceOperations, DataTable componentInterfaces)
        {
            if (defn.Rows.Count == 0) return null;
            DataRow r = defn.Rows[0];
            var list = new PermissionListDefinition
            {
                ClassId = DbValue.Text(r, "CLASSID"),
                Description = DbValue.Text(r, "CLASSDEFNDESC"),
                LongDescription = DbValue.LongText(r, "DESCRLONG"),
                TimeoutMinutes = DbValue.Int(r, "TIMEOUTMINUTES"),
                DefaultNavigatorHomepage = DbValue.Text(r, "DEFAULTBPM"),
                StartAppServer = DbValue.Int(r, "STARTAPPSERVER"),
                AllowPasswordEmail = DbValue.Int(r, "ALLOWPSWDEMAIL"),
            };

            foreach (DataRow row in items.Rows)
            {
                list.Items.Add(new AuthItem(
                    DbValue.Text(row, "MENUNAME"),
                    DbValue.Text(row, "BARNAME"),
                    DbValue.Text(row, "BARITEMNAME"),
                    DbValue.Text(row, "PNLITEMNAME"),
                    DbValue.Int(row, "DISPLAYONLY") == 1,
                    DbValue.Int(row, "AUTHORIZEDACTIONS")));
            }
            list.Items.Sort((a, b) => string.CompareOrdinal(a.SortKey, b.SortKey));

            foreach (DataRow row in serviceOperations.Rows)
                list.ServiceOperations.Add((DbValue.Text(row, "IB_OPERATIONNAME"), DbValue.Int(row, "AUTHORIZEDACTIONS")));
            list.ServiceOperations.Sort((a, b) => string.CompareOrdinal(a.Operation, b.Operation));

            foreach (DataRow row in componentInterfaces.Rows)
                list.ComponentInterfaces.Add((DbValue.Text(row, "BCNAME"), DbValue.Text(row, "BCMETHOD"), DbValue.Int(row, "AUTHORIZEDACTIONS")));
            list.ComponentInterfaces.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.ComponentInterface, b.ComponentInterface);
                return c != 0 ? c : string.CompareOrdinal(a.Method, b.Method);
            });
            return list;
        }
    }

    /// <summary>One PSAUTHITEM row.</summary>
    public sealed record AuthItem(string MenuName, string BarName, string BarItemName, string PanelItemName, bool DisplayOnly, int AuthorizedActions)
    {
        /// <summary>A web library (iScript) grant rather than a menu/component/page one.</summary>
        public bool IsWebLibrary => MenuName.StartsWith("WEBLIB_", StringComparison.OrdinalIgnoreCase);

        internal string SortKey => $"{MenuName}\u0001{BarName}\u0001{BarItemName}\u0001{PanelItemName}";
    }
}
