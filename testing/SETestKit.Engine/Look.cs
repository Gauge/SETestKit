using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace SETestKit.Testing
{
    /// <summary>
    /// Every lookup of a game type or member by string goes through here so a rename never crashes or
    /// silently falls back to defaults: missing names are recorded and printed once at engine start.
    /// </summary>
    internal static class Look
    {
        static readonly object Gate = new object();
        static readonly List<string> Missing = new List<string>();
        static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);

        internal static void Record(string name)
        {
            if (string.IsNullOrEmpty(name))
                return;
            lock (Gate)
                if (Seen.Add(name))
                    Missing.Add(name);
        }

        internal static Type Type(string assemblyQualifiedName)
        {
            Type found = System.Type.GetType(assemblyQualifiedName, false);
            if (found == null)
                Record(assemblyQualifiedName.Split(',')[0].Trim());
            return found;
        }

        internal static FieldInfo Field(Type type, string name, BindingFlags flags)
        {
            FieldInfo found = type?.GetField(name, flags);
            if (found == null)
                Record((type?.Name ?? "?") + "." + name);
            return found;
        }

        internal static MethodInfo Method(Type type, string name, BindingFlags flags, Type[] parameters = null)
        {
            MethodInfo found = type == null ? null
                : parameters == null ? type.GetMethod(name, flags)
                : type.GetMethod(name, flags, null, parameters, null);
            if (found == null)
                Record((type?.Name ?? "?") + "." + name);
            return found;
        }

        internal static PropertyInfo Property(Type type, string name, BindingFlags flags)
        {
            PropertyInfo found = type?.GetProperty(name, flags);
            if (found == null)
                Record((type?.Name ?? "?") + "." + name);
            return found;
        }

        internal static bool InterfaceMember(Type iface, string name)
        {
            if (iface == null)
            {
                Record("?." + name);
                return false;
            }
            foreach (Type t in iface.GetInterfaces().Prepend(iface))
                foreach (MethodInfo m in t.GetMethods())
                    if (m.Name == name || m.IsSpecialName && m.Name.Length > 4 && m.Name.Substring(4) == name)
                        return true;
            Record(iface.Name + "." + name);
            return false;
        }

        internal static string[] All()
        {
            lock (Gate)
                return Missing.ToArray();
        }

        internal static void Report()
        {
            string[] all = All();
            if (all.Length > 0)
                Console.WriteLine("SETestKit: missing game members: " + string.Join(", ", all));
        }
    }
}
