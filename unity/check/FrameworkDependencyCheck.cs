using System;
using System.IO;
using System.Reflection;

// Unity's netstandard2.1 assemblies cannot run in this .NET Framework test harness.
class FrameworkDependencyCheck
{
    static int Main(string[] args)
    {
        foreach (var file in Directory.GetFiles(args[0], "*.dll"))
        {
            var assembly = Assembly.ReflectionOnlyLoadFrom(Path.GetFullPath(file));
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name != "netstandard" || reference.Version < new Version(2, 1)) continue;
                Console.Error.WriteLine(Path.GetFileName(file) + " requires netstandard " + reference.Version +
                    ". This .NET Framework harness needs the net462 NuGet builds of Jint and Acornima, not Unity's Plugins folder. Unity's bundled DLLs do not need to change.");
                return 1;
            }
        }
        return 0;
    }
}
