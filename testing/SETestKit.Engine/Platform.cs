using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using VRage.FileSystem;

namespace SETestKit.Testing
{
    /// <summary>Any interface of the game, doing nothing: results are 0, "" or another one of these. Set(...) overrides members.</summary>
    public class Idle : DispatchProxy
    {
        static readonly MethodInfo Creator = typeof(DispatchProxy).GetMethods().First(m => m.Name == "Create" && m.GetGenericArguments().Length == 2);
        readonly Dictionary<string, Func<object[], object>> own = new Dictionary<string, Func<object[], object>>();

        public static T Of<T>(params (string name, Func<object[], object> does)[] members) where T : class
        {
            var idle = (Idle)(object)Of(typeof(T));
            foreach (var member in members)
                idle.own[member.name] = member.does;
            return (T)(object)idle;
        }

        static object Of(Type type) { return Creator.MakeGenericMethod(type, typeof(Idle)).Invoke(null, null); }

        protected override object Invoke(MethodInfo method, object[] arguments)
        {
            Func<object[], object> does;
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
                if (arguments[i] == null && parameters[i].ParameterType.IsByRef && parameters[i].ParameterType.GetElementType().IsValueType)
                    arguments[i] = Activator.CreateInstance(parameters[i].ParameterType.GetElementType());
            lock (own)
            {
                if (own.TryGetValue(method.Name, out does) || method.IsSpecialName && own.TryGetValue(method.Name.Substring(4), out does))
                    return does(arguments);
                Type type = method.ReturnType;
                if (type == typeof(void))
                    return null;
                if (type.IsValueType)
                    return Activator.CreateInstance(type);
                if (type == typeof(string))
                    return "";
                if (type.IsArray)
                    return Array.CreateInstance(type.GetElementType(), 0);
                if (!type.IsInterface || type.IsGenericType)
                    return null;
                object made = Of(type);
                own[method.Name] = a => made;
                return made;
            }
        }
    }

    /// <summary>Finds the game's files by Windows paths in any upper or lower case, on Linux too.</summary>
    internal sealed class AnyCaseFiles : IFileProvider
    {
        readonly Dictionary<string, Dictionary<string, string>> folders = new Dictionary<string, Dictionary<string, string>>();

        string Find(string path)
        {
            if (string.IsNullOrEmpty(path) || Path.DirectorySeparatorChar == '\\')
                return path;
            path = path.Replace('\\', '/');
            if (File.Exists(path) || Directory.Exists(path))
                return path;
            string at = "/";
            foreach (string part in Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (!Inside(at).TryGetValue(part, out at))
                    return path;
            return at;
        }

        Dictionary<string, string> Inside(string folder)
        {
            lock (folders)
            {
                Dictionary<string, string> inside;
                if (!folders.TryGetValue(folder, out inside))
                {
                    folders[folder] = inside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (Directory.Exists(folder))
                        foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
                            inside[Path.GetFileName(entry)] = entry;
                }
                return inside;
            }
        }

        public Stream Open(string path, FileMode mode, FileAccess access, FileShare share)
        {
            path = Find(path);
            if (mode == FileMode.Open && !File.Exists(path))
                return null;
            try
            {
                // In one piece: the game relies on reads that never return less than it asked for.
                if (mode == FileMode.Open && access == FileAccess.Read)
                    return new MemoryStream(File.ReadAllBytes(path), false);
                return File.Open(path, mode, access, share);
            }
            catch (Exception) { return null; }
        }

        public bool DirectoryExists(string path) { return Directory.Exists(Find(path)); }
        public bool FileExists(string path) { return File.Exists(Find(path)); }

        public IEnumerable<string> GetFiles(string path, string filter, MySearchOption option)
        {
            path = Find(path);
            return Directory.Exists(path) ? Directory.GetFiles(path, filter, (SearchOption)option) : null;
        }
    }
}
