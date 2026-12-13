using System.Reflection;
static class DumpPc
{
    public static void Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        int i = 0;
        var t = typeof(AppRefiner.Commands.BuiltIn.DebugMetadataPeopleCodeSaveCommand);
        var m = t.GetMethod("DumpPrograms", BindingFlags.NonPublic | BindingFlags.Static)!;
        Action<string, string> sink = (name, program) =>
            File.WriteAllText(Path.Combine(outDir, $"stage{++i:00}.pcode"), "/* " + name + " */\n" + program);
        m.Invoke(null, new object[] { sink });
    }
}
