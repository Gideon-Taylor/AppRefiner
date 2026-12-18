namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// App Designer project object types (PSPROJECTITEM.OBJECTTYPE numbering, which is also what
    /// <see cref="LiveProject.LiveProjectItem.ObjectType"/> reports). Only the types sync knows about.
    /// </summary>
    public static class ProjectObjectType
    {
        public const int Record = 0;
        public const int Index = 1;
        public const int Field = 2;
        public const int FieldFormat = 3;
        public const int TranslateValue = 4;
        public const int Page = 5;
        public const int Menu = 6;
        public const int Component = 7;
        public const int RecordPeopleCode = 8;
        public const int MenuPeopleCode = 9;
        public const int Query = 10;
        public const int TreeStructure = 11;
        public const int Tree = 12;
        public const int AccessGroup = 13;
        public const int ProcessDefinition = 20;
        public const int JobDefinition = 23;
        public const int Recurrence = 24;
        public const int MessageCatalogEntry = 25;
        public const int Role = 19;
        public const int Sql = 30;
        public const int FileLayout = 31;
        public const int AppEngineProgram = 33;
        public const int AppEngineSection = 34;
        public const int MessagePeopleCode = 39;
        public const int SubscriptionPeopleCode = 40;
        public const int ComponentInterfacePeopleCode = 42;
        public const int Message = 37;
        public const int AppEnginePeopleCode = 43;
        public const int PagePeopleCode = 44;
        public const int ComponentPeopleCode = 46;
        public const int ComponentRecordPeopleCode = 47;
        public const int ComponentRecFieldPeopleCode = 48;
        public const int Image = 49;
        public const int StyleSheet = 50;
        public const int Html = 51;
        public const int PermissionList = 53;
        public const int PortalRegistry = 55;
        public const int AppPackage = 57;
        public const int AppPackagePeopleCode = 58;
        public const int Service = 79;
        public const int ServiceOperation = 80;
        public const int ServiceOperationHandler = 81;
        public const int ServiceOperationVersion = 82;
        public const int ServiceOperationRouting = 83;
        public const int IbQueue = 84;
        public const int BipTemplate = 85;
        public const int BipReport = 86;
        public const int BipFile = 87;
        public const int BipDataSource = 88;
        public const int MessageSchema = 90;
        public const int ConnectedQuery = 91;
        public const int Document = 92;
        public const int XmlDocument = 93;
        /// <summary>"Dependency Documents": what inserting any document's keys by key alone makes; not a real part.</summary>
        public const int DependencyDocument = 95;
        public const int DocumentSchema = 96;
        public const int JsonDocument = 110;
        public const int HtmlDocument = 120;
    }
}
