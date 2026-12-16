using System.Runtime.InteropServices;

namespace EnCn.LiveTranslator.UnityIl2Cpp;

internal static unsafe class Il2Cpp
{
    private const string Library = "GameAssembly.dll";
    private const CallingConvention Convention = CallingConvention.Cdecl;

    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_domain_get();
    [DllImport(Library, CallingConvention = Convention)] private static extern nint* il2cpp_domain_get_assemblies(nint domain, out nuint count);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_assembly_get_image(nint assembly);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_image_get_name(nint image);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_class_from_name(nint image, [MarshalAs(UnmanagedType.LPUTF8Str)] string ns, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_class_get_method_from_name(nint cls, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int argc);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_class_get_methods(nint cls, ref nint iterator);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_method_get_name(nint method);
    [DllImport(Library, CallingConvention = Convention)] private static extern uint il2cpp_method_get_param_count(nint method);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_method_get_param(nint method, uint index);
    [DllImport(Library, CallingConvention = Convention)] private static extern int il2cpp_type_get_type(nint type);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_class_get_type(nint cls);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_type_get_object(nint type);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_object_unbox(nint obj);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_runtime_invoke(nint method, nint obj, nint* args, out nint exception);
    [DllImport(Library, CallingConvention = Convention)] internal static extern nint il2cpp_object_get_class(nint obj);
    [DllImport(Library, CallingConvention = Convention)] internal static extern nint il2cpp_object_get_virtual_method(nint obj, nint method);
    [DllImport(Library, CallingConvention = Convention)] private static extern char* il2cpp_string_chars(nint value);
    [DllImport(Library, CallingConvention = Convention)] private static extern int il2cpp_string_length(nint value);
    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_string_new_utf16(char* value, int length);
    [DllImport(Library, CallingConvention = Convention)] private static extern nuint il2cpp_array_length(nint array);
    [DllImport(Library, CallingConvention = Convention)] private static extern uint il2cpp_array_object_header_size();
    [DllImport(Library, CallingConvention = Convention)] private static extern nuint il2cpp_gchandle_new(nint obj, byte pinned);
    [DllImport(Library, CallingConvention = Convention)] private static extern nuint il2cpp_gchandle_new_weakref(nint obj, byte trackResurrection);
    [DllImport(Library, CallingConvention = Convention)] internal static extern nint il2cpp_gchandle_get_target(nuint handle);
    [DllImport(Library, CallingConvention = Convention)] internal static extern void il2cpp_gchandle_free(nuint handle);

    [DllImport(Library, CallingConvention = Convention)] private static extern nint il2cpp_class_get_field_from_name(nint cls, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Library, CallingConvention = Convention)] private static extern void il2cpp_field_get_value(nint obj, nint field, int* value);
    internal static nint Field(nint cls, string name) => il2cpp_class_get_field_from_name(cls, name) is var field && field != 0
        ? field : throw new MissingFieldException(name);
    internal static int ReadIntField(nint obj, nint field)
    {
        int result;
        il2cpp_field_get_value(obj, field, &result);
        return result;
    }
    internal static nuint Hold(nint obj) => il2cpp_gchandle_new(obj, 0);
    internal static nuint Weak(nint obj) => il2cpp_gchandle_new_weakref(obj, 0);
    internal static nint BoxedType(nint cls) => il2cpp_type_get_object(il2cpp_class_get_type(cls));
    internal static bool Boolean(nint obj) => obj != 0 && *(byte*)il2cpp_object_unbox(obj) != 0;
    internal static int Int32(nint obj) => obj == 0 ? 0 : *(int*)il2cpp_object_unbox(obj);
    internal static float Single(nint obj, int component = 0) => obj == 0 ? 0 : ((float*)il2cpp_object_unbox(obj))[component];

    [DllImport(Library, CallingConvention = Convention)] internal static extern nint il2cpp_object_new(nint cls);

    internal static nint Class(string assembly, string ns, string name)
    {
        var images = il2cpp_domain_get_assemblies(il2cpp_domain_get(), out var count);
        for (nuint i = 0; i < count; i++)
        {
            var image = il2cpp_assembly_get_image(images[i]);
            if (Marshal.PtrToStringUTF8(il2cpp_image_get_name(image)) != assembly) continue;
            var cls = il2cpp_class_from_name(image, ns, name);
            if (cls != 0) return cls;
            break;
        }
        throw new MissingMemberException(assembly, ns + "." + name);
    }

    internal static nint Method(nint cls, string name, int argc = 0) =>
        il2cpp_class_get_method_from_name(cls, name, argc) is var method && method != 0
            ? method : throw new MissingMethodException(name);

    internal static nint StringMethod(nint cls, string name, uint argc)
    {
        nint iterator = 0;
        while (il2cpp_class_get_methods(cls, ref iterator) is var method && method != 0)
        {
            if (il2cpp_method_get_param_count(method) == argc
                && Marshal.PtrToStringUTF8(il2cpp_method_get_name(method)) == name
                && il2cpp_type_get_type(il2cpp_method_get_param(method, 0)) == 14) // IL2CPP_TYPE_STRING
                return method;
        }
        throw new MissingMethodException(name);
    }

    internal static nint Invoke(nint method, nint obj = 0, ReadOnlySpan<nint> args = default)
    {
        fixed (nint* pointer = args)
        {
            var result = il2cpp_runtime_invoke(method, obj, pointer, out var exception);
            if (exception != 0)
                throw new InvalidOperationException("Unity rejected " + Marshal.PtrToStringUTF8(il2cpp_method_get_name(method)));
            return result;
        }
    }

    internal static string ReadString(nint value, int max = 8000)
    {
        if (value == 0) return "";
        var length = il2cpp_string_length(value);
        return length <= max ? new string(il2cpp_string_chars(value), 0, length) : "";
    }

    internal static nint String(string value)
    {
        fixed (char* pointer = value) return il2cpp_string_new_utf16(pointer, value.Length);
    }

    internal static ReadOnlySpan<nint> Objects(nint array) => array == 0 ? [] :
        new((void*)(array + (int)il2cpp_array_object_header_size()), checked((int)il2cpp_array_length(array)));
}
