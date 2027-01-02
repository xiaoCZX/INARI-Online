using System;
using System.Reflection;
using System.Reflection.Emit;

namespace InariOnline.Game.Coop
{
    // Bind the supported game's private members once. Frame callbacks can then read value fields without boxing.
    internal static class BossChallengeBindings
    {
        private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic;

        internal static Func<T, TValue> Read<T, TValue>(string name)
        {
            var field = FindField<T, TValue>(name);
            var method = new DynamicMethod("read_" + name, typeof(TValue), new[] { typeof(T) }, typeof(T), skipVisibility: true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<T, TValue>)method.CreateDelegate(typeof(Func<T, TValue>));
        }

        internal static Action<T, TValue> Write<T, TValue>(string name)
        {
            var field = FindField<T, TValue>(name);
            if (field.IsInitOnly) throw new InvalidOperationException("Cannot write field " + name);
            var method = new DynamicMethod("write_" + name, typeof(void), new[] { typeof(T), typeof(TValue) }, typeof(T), skipVisibility: true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<T, TValue>)method.CreateDelegate(typeof(Action<T, TValue>));
        }

        internal static T Bind<T>(Type owner, string name, bool isStatic, params Type[] parameters) where T : Delegate
        {
            var method = owner.GetMethod(name, Declared | (isStatic ? BindingFlags.Static : BindingFlags.Instance), null, parameters, null);
            if (method == null) throw new MissingMethodException(owner.FullName, name);
            return (T)method.CreateDelegate(typeof(T));
        }

        private static FieldInfo FindField<T, TValue>(string name)
        {
            var field = typeof(T).GetField(name, Declared | BindingFlags.Instance);
            if (field?.FieldType != typeof(TValue)) throw new MissingFieldException(typeof(T).FullName, name);
            return field;
        }
    }
}
