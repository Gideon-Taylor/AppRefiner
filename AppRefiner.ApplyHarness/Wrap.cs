static class Wrap { public static void Run(string path) {
 var rec = new AppRefiner.CodeAssist.ProgramKeys(new[] { (AppRefiner.Database.PSCLASSID.RECORD, "ZZ_REC"), (AppRefiner.Database.PSCLASSID.FIELD, "ZZ_FLD"), (AppRefiner.Database.PSCLASSID.METHOD, "FieldChange") });
 string fn = AppRefiner.CodeAssist.Managed.PeopleCodeSave.SaveFunction("ArSave1", rec, "ZZ_REC.ZZ_FLD.FieldChange", "If\tTrue Then\r\n   WinMessage(\"é\");\r\nEnd-If;");
 File.WriteAllText(path, "import %metadata:*;\nimport %metadata:PeopleCodeProgram:*;\n\n" + fn + "\nLocal string &result = ArSave1();\n"); } }
