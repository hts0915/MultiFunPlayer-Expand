#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <string>

struct Il2CppDomain;
struct Il2CppAssembly;
struct Il2CppImage;
struct Il2CppClass;
struct Il2CppType;
struct Il2CppObject;
struct Il2CppString;
struct Il2CppArray;
struct Il2CppThread;
struct MethodInfo;
struct FieldInfo;
struct PropertyInfo;

struct Vector3 {
    float x;
    float y;
    float z;
};

struct Il2CppApi {
    HMODULE module = nullptr;

    Il2CppDomain* (*domain_get)() = nullptr;
    const Il2CppAssembly** (*domain_get_assemblies)(const Il2CppDomain* domain, size_t* size) = nullptr;
    const Il2CppImage* (*assembly_get_image)(const Il2CppAssembly* assembly) = nullptr;
    const char* (*image_get_name)(const Il2CppImage* image) = nullptr;
    size_t (*image_get_class_count)(const Il2CppImage* image) = nullptr;
    const Il2CppClass* (*image_get_class)(const Il2CppImage* image, size_t index) = nullptr;

    Il2CppClass* (*class_from_name)(const Il2CppImage* image, const char* namespaze, const char* name) = nullptr;
    const char* (*class_get_name)(Il2CppClass* klass) = nullptr;
    const char* (*class_get_namespace)(Il2CppClass* klass) = nullptr;
    Il2CppClass* (*class_get_parent)(Il2CppClass* klass) = nullptr;
    const Il2CppType* (*class_get_type)(Il2CppClass* klass) = nullptr;
    bool (*class_is_abstract)(const Il2CppClass* klass) = nullptr;
    bool (*class_is_subclass_of)(Il2CppClass* klass, Il2CppClass* klassc, bool check_interfaces) = nullptr;
    const MethodInfo* (*class_get_method_from_name)(Il2CppClass* klass, const char* name, int argsCount) = nullptr;
    const MethodInfo* (*class_get_methods)(Il2CppClass* klass, void** iter) = nullptr;
    FieldInfo* (*class_get_field_from_name)(Il2CppClass* klass, const char* name) = nullptr;
    const PropertyInfo* (*class_get_property_from_name)(Il2CppClass* klass, const char* name) = nullptr;
    const MethodInfo* (*property_get_get_method)(const PropertyInfo* prop) = nullptr;
    const MethodInfo* (*property_get_set_method)(const PropertyInfo* prop) = nullptr;
    const char* (*method_get_name)(const MethodInfo* method) = nullptr;
    uint32_t (*method_get_param_count)(const MethodInfo* method) = nullptr;

    Il2CppObject* (*type_get_object)(const Il2CppType* type) = nullptr;
    Il2CppClass* (*object_get_class)(Il2CppObject* obj) = nullptr;
    void* (*object_unbox)(Il2CppObject* obj) = nullptr;
    Il2CppObject* (*runtime_invoke)(const MethodInfo* method, void* obj, void** params, Il2CppObject** exc) = nullptr;

    void (*field_get_value)(Il2CppObject* obj, FieldInfo* field, void* value) = nullptr;
    Il2CppObject* (*field_get_value_object)(FieldInfo* field, Il2CppObject* obj) = nullptr;
    void (*field_set_value)(Il2CppObject* obj, FieldInfo* field, void* value) = nullptr;

    const wchar_t* (*string_chars)(Il2CppString* str) = nullptr;
    int32_t (*string_length)(Il2CppString* str) = nullptr;

    uint32_t (*array_length)(Il2CppArray* array) = nullptr;
    int32_t (*array_element_size)(const Il2CppClass* array_class) = nullptr;
    size_t (*array_object_header_size)() = nullptr;

    uint32_t (*gchandle_new)(Il2CppObject* obj, bool pinned) = nullptr;
    uint32_t (*gchandle_new_weakref)(Il2CppObject* obj, bool track_resurrection) = nullptr;
    Il2CppObject* (*gchandle_get_target)(uint32_t gchandle) = nullptr;
    void (*gchandle_free)(uint32_t gchandle) = nullptr;

    Il2CppThread* (*thread_current)() = nullptr;
    Il2CppThread* (*thread_attach)(Il2CppDomain* domain) = nullptr;

    void* (*resolve_icall)(const char* name) = nullptr;

    bool Load(HMODULE gameAssembly) {
        if (!gameAssembly) return false;
        module = gameAssembly;

        auto load = [&](auto& fn, const char* name) -> bool {
            fn = reinterpret_cast<std::remove_reference_t<decltype(fn)>>(GetProcAddress(gameAssembly, name));
            return fn != nullptr;
        };

        bool ok = true;
        ok &= load(domain_get, "il2cpp_domain_get");
        ok &= load(domain_get_assemblies, "il2cpp_domain_get_assemblies");
        ok &= load(assembly_get_image, "il2cpp_assembly_get_image");
        ok &= load(image_get_name, "il2cpp_image_get_name");
        ok &= load(class_from_name, "il2cpp_class_from_name");
        ok &= load(class_get_name, "il2cpp_class_get_name");
        ok &= load(class_get_type, "il2cpp_class_get_type");
        ok &= load(class_get_method_from_name, "il2cpp_class_get_method_from_name");
        ok &= load(type_get_object, "il2cpp_type_get_object");
        ok &= load(object_get_class, "il2cpp_object_get_class");
        ok &= load(object_unbox, "il2cpp_object_unbox");
        ok &= load(runtime_invoke, "il2cpp_runtime_invoke");
        ok &= load(string_chars, "il2cpp_string_chars");
        ok &= load(string_length, "il2cpp_string_length");
        ok &= load(array_length, "il2cpp_array_length");
        ok &= load(gchandle_new_weakref, "il2cpp_gchandle_new_weakref");
        ok &= load(gchandle_get_target, "il2cpp_gchandle_get_target");
        ok &= load(gchandle_free, "il2cpp_gchandle_free");
        ok &= load(thread_current, "il2cpp_thread_current");
        ok &= load(thread_attach, "il2cpp_thread_attach");

        // Optional / nice-to-have exports
        load(image_get_class_count, "il2cpp_image_get_class_count");
        load(image_get_class, "il2cpp_image_get_class");
        load(class_get_namespace, "il2cpp_class_get_namespace");
        load(class_get_parent, "il2cpp_class_get_parent");
        load(class_is_abstract, "il2cpp_class_is_abstract");
        load(class_is_subclass_of, "il2cpp_class_is_subclass_of");
        load(class_get_methods, "il2cpp_class_get_methods");
        load(class_get_field_from_name, "il2cpp_class_get_field_from_name");
        load(class_get_property_from_name, "il2cpp_class_get_property_from_name");
        load(property_get_get_method, "il2cpp_property_get_get_method");
        load(property_get_set_method, "il2cpp_property_get_set_method");
        load(method_get_name, "il2cpp_method_get_name");
        load(method_get_param_count, "il2cpp_method_get_param_count");
        load(field_get_value, "il2cpp_field_get_value");
        load(field_get_value_object, "il2cpp_field_get_value_object");
        load(field_set_value, "il2cpp_field_set_value");
        load(array_element_size, "il2cpp_array_element_size");
        load(array_object_header_size, "il2cpp_array_object_header_size");
        load(gchandle_new, "il2cpp_gchandle_new");
        load(resolve_icall, "il2cpp_resolve_icall");

        return ok;
    }

    size_t ArrayHeaderSize() const {
        if (array_object_header_size)
            return array_object_header_size();
        return sizeof(void*) * 4; // Il2CppObject(2*ptr) + bounds(ptr) + max_length(ptr)
    }

    std::string ReadStringUtf8(Il2CppString* str) const {
        if (!str || !string_chars || !string_length)
            return {};
        int32_t len = string_length(str);
        if (len <= 0 || len > 16384)
            return {};
        const wchar_t* chars = string_chars(str);
        if (!chars)
            return {};
        int utf8Len = WideCharToMultiByte(CP_UTF8, 0, chars, len, nullptr, 0, nullptr, nullptr);
        if (utf8Len <= 0)
            return {};
        std::string out(static_cast<size_t>(utf8Len), '\0');
        WideCharToMultiByte(CP_UTF8, 0, chars, len, out.data(), utf8Len, nullptr, nullptr);
        return out;
    }

    Il2CppObject* ReadArrayObject(Il2CppArray* arr, uint32_t index) const {
        if (!arr) return nullptr;
        uint8_t* base = reinterpret_cast<uint8_t*>(arr) + ArrayHeaderSize();
        return reinterpret_cast<Il2CppObject**>(base)[index];
    }

    Vector3 ReadArrayVector3(Il2CppArray* arr, uint32_t index) const {
        if (!arr) return { 0.0f, 0.0f, 0.0f };
        uint8_t* base = reinterpret_cast<uint8_t*>(arr) + ArrayHeaderSize();
        return reinterpret_cast<Vector3*>(base)[index];
    }
};
