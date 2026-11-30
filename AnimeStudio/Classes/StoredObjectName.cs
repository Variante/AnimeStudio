using System;
using System.Collections.Generic;
using System.Linq;

namespace AnimeStudio
{
    /// <summary>
    /// The name an object stores, read the same way whether or not this run
    /// parsed the object's class.
    /// </summary>
    /// <remarks>
    /// A run parses only its requested types plus their dependencies and keeps
    /// every other object as a generic <see cref="Object"/>, whose
    /// <see cref="Object.Name"/> is empty. A name taken from Object.Name (a
    /// PPtr's Name, a resolved reference's targetName) therefore depended on
    /// which types shared the run. For a parsed object this returns its Name
    /// unchanged; for a generic one it reads the stored name by the class's
    /// rule: NamedObject subclasses and GameObject: m_Name; MonoScript: m_Name,
    /// else m_ClassName; MonoBehaviour: m_Name, else its script's name;
    /// Animator: its GameObject's name; any other class: "".
    /// </remarks>
    public static class StoredObjectName
    {
        private const int MaxDepth = 3;

        private static readonly HashSet<ClassIDType> NamedObjectClassIds = typeof(NamedObject).Assembly
            .GetTypes()
            .Where(type => type.IsClass && type.IsSubclassOf(typeof(NamedObject)))
            .Select(type => Enum.TryParse<ClassIDType>(type.Name, out var classId) ? classId : ClassIDType.UnknownType)
            .Where(classId => classId != ClassIDType.UnknownType)
            .ToHashSet();

        private sealed class StoredNamedObject : NamedObject
        {
            public StoredNamedObject(ObjectReader reader) : base(reader) { }
        }

        private sealed class StoredComponent : Component
        {
            public StoredComponent(ObjectReader reader) : base(reader) { }
        }

        /// <summary>The stored name, or "" when there is none or it cannot be read.</summary>
        public static string Get(Object target) => TryGet(target, out var name) ? name : string.Empty;

        /// <summary>False only when the class stores a name that could not be read.</summary>
        public static bool TryGet(Object target, out string name) => TryGet(target, 0, out name);

        // Follow references untyped: PPtr<T>.TryGet(out T) rejects a target
        // this run kept as a generic Object, which is exactly the case here.
        private static bool TryGet(Object target, int depth, out string name)
        {
            name = string.Empty;
            if (target == null || depth > MaxDepth)
            {
                return true;
            }
            if (target.GetType() != typeof(Object))
            {
                name = target.Name ?? string.Empty;
                return true;
            }
            var position = target.reader.Position;
            try
            {
                switch (target.type)
                {
                    case ClassIDType.MonoBehaviour:
                    {
                        var behaviour = new MonoBehaviour(target.reader);
                        if (!string.IsNullOrEmpty(behaviour.m_Name))
                        {
                            name = behaviour.m_Name;
                            return true;
                        }
                        return !behaviour.m_Script.TryGet<Object>(out var script) || TryGet(script, depth + 1, out name);
                    }
                    case ClassIDType.MonoScript:
                        name = new MonoScript(target.reader).Name ?? string.Empty;
                        return true;
                    case ClassIDType.GameObject:
                        name = new GameObject(target.reader).m_Name ?? string.Empty;
                        return true;
                    case ClassIDType.Animator:
                    {
                        var gameObject = new StoredComponent(target.reader).m_GameObject;
                        return !gameObject.TryGet<Object>(out var owner) || TryGet(owner, depth + 1, out name);
                    }
                }
                if (NamedObjectClassIds.Contains(target.type))
                {
                    name = new StoredNamedObject(target.reader).m_Name ?? string.Empty;
                }
                return true;
            }
            catch (Exception e)
            {
                Logger.Warning(
                    $"Unreadable stored name for {target.type} PathID {target.m_PathID} in {target.assetsFile?.fileName}: " +
                    $"{e.GetType().Name}: {e.Message}"
                );
                name = string.Empty;
                return false;
            }
            finally
            {
                target.reader.Position = position;
            }
        }
    }
}
