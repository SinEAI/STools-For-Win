using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace STools.Features.Brightness;

/// <summary>Local root\WMI calls. Each operation owns its COM apartment and interfaces on the calling thread.</summary>
internal static unsafe class BrightnessWmi
{
    private const string MethodsClass = "WmiMonitorBrightnessMethods";
    private const string SetMethod = "WmiSetBrightness";

    // WBEM_E_NOT_FOUND, WBEM_E_NOT_SUPPORTED, WBEM_E_INVALID_CLASS.
    internal static bool ProviderUnavailable(int hr) => (uint)hr is 0x80041002 or 0x8004100c or 0x80041010;

    internal static Dictionary<string, int> ReadActive()
    {
        using var apartment = new Apartment();
        using var services = Connect();
        using var rows = Query(services, "SELECT InstanceName, CurrentBrightness, Active FROM WmiMonitorBrightness");
        var levels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            using var row = Next(rows);
            if (row.Pointer == 0) return levels;

            using var active = ReadProperty(row, "Active");
            if (active.VarType == VarEnum.VT_BOOL && !active.As<bool>()) continue;
            using var name = ReadProperty(row, "InstanceName");
            using var level = ReadProperty(row, "CurrentBrightness");
            if (name.As<string>() is string key) levels[key] = level.As<byte>();
        }
    }

    internal static bool Set(string instanceName, byte level)
    {
        using var apartment = new Apartment();
        using var services = Connect();
        using var rows = Query(services, "SELECT * FROM " + MethodsClass);
        while (true)
        {
            using var row = Next(rows);
            if (row.Pointer == 0) return false;

            using var name = ReadProperty(row, "InstanceName");
            if (!string.Equals(instanceName, name.As<string>(), StringComparison.OrdinalIgnoreCase)) continue;

            using var path = ReadProperty(row, "__RELPATH");
            using var parameters = CreateSetParameters(services, level);
            using var objectPath = new Bstr(path.As<string>() ?? throw new InvalidDataException("亮度实例没有 WMI 对象路径。"));
            using var methodName = new Bstr(SetMethod);
            // IWbemServices::ExecMethod
            var exec = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint, nint*, nint*, int>)services.Slot(24);
            Check(exec(services.Pointer, objectPath.Value, methodName.Value, 0, 0, parameters.Pointer, null, null));
            return true;
        }
    }

    internal static ComPointer CreateSetParameters(ComPointer services, byte level)
    {
        using var className = new Bstr(MethodsClass);
        nint result = 0;
        // IWbemServices::GetObject
        var getObject = (delegate* unmanaged[Stdcall]<nint, nint, int, nint, nint*, nint*, int>)services.Slot(6);
        Check(getObject(services.Pointer, className.Value, 0, 0, &result, null));
        using var definition = new ComPointer(result);

        // IWbemClassObject::GetMethod and SpawnInstance
        var getMethod = (delegate* unmanaged[Stdcall]<nint, char*, int, nint*, nint*, int>)definition.Slot(19);
        fixed (char* name = SetMethod) Check(getMethod(definition.Pointer, name, 0, &result, null));
        using var signature = new ComPointer(result);
        var spawn = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)signature.Slot(15);
        Check(spawn(signature.Pointer, 0, &result));
        var input = new ComPointer(result);
        try
        {
            // WMI maps CIM_UINT32 to VT_I4 and CIM_UINT8 to VT_UI1.
            PutProperty(input, "Timeout", ComVariant.Create(1));
            PutProperty(input, "Brightness", ComVariant.Create(level));
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    internal static ComPointer Connect()
    {
        var locatorClass = new Guid("4590f811-1d3a-11d0-891f-00aa004b2e24");
        var locatorInterface = new Guid("dc12a687-737f-11cf-884d-00aa004b2e24");
        Check(CoCreateInstance(in locatorClass, 0, 1, in locatorInterface, out var locatorPointer));
        using var locator = new ComPointer(locatorPointer);
        using var resource = new Bstr(@"root\WMI");
        nint servicePointer = 0;
        // IWbemLocator::ConnectServer
        var connect = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int, nint, nint, nint*, int>)locator.Slot(3);
        Check(connect(locator.Pointer, resource.Value, 0, 0, 0, 0, 0, 0, &servicePointer));
        var services = new ComPointer(servicePointer);
        try
        {
            // RPC_C_AUTHN_WINNT, RPC_C_AUTHN_LEVEL_CALL, RPC_C_IMP_LEVEL_IMPERSONATE.
            Check(CoSetProxyBlanket(servicePointer, 10, 0, 0, 3, 3, 0, 0));
            return services;
        }
        catch
        {
            services.Dispose();
            throw;
        }
    }

    internal static ComPointer Query(ComPointer services, string query)
    {
        using var language = new Bstr("WQL");
        using var text = new Bstr(query);
        nint result = 0;
        // IWbemServices::ExecQuery, WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY
        var exec = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint*, int>)services.Slot(20);
        Check(exec(services.Pointer, language.Value, text.Value, 0x30, 0, &result));
        return new ComPointer(result);
    }

    internal static ComPointer Next(ComPointer rows)
    {
        nint result = 0;
        uint returned = 0;
        // IEnumWbemClassObject::Next(WBEM_INFINITE, 1, ...)
        var next = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, uint*, int>)rows.Slot(4);
        Check(next(rows.Pointer, -1, 1, &result, &returned));
        return new ComPointer(result);
    }

    internal static ComVariant ReadProperty(ComPointer row, string name)
    {
        ComVariant value = default;
        // IWbemClassObject::Get
        var get = (delegate* unmanaged[Stdcall]<nint, char*, int, ComVariant*, int*, int*, int>)row.Slot(4);
        fixed (char* property = name) Check(get(row.Pointer, property, 0, &value, null, null));
        return value;
    }

    private static void PutProperty(ComPointer row, string name, ComVariant value)
    {
        // IWbemClassObject::Put on an existing instance property infers its CIM type.
        var put = (delegate* unmanaged[Stdcall]<nint, char*, int, ComVariant*, int, int>)row.Slot(5);
        fixed (char* property = name) Check(put(row.Pointer, property, 0, &value, 0));
    }

    private static void Check(int hr)
    {
        if (hr < 0) throw new COMException("WMI 调用失败 (0x" + hr.ToString("X8") + ")", hr);
    }

    internal readonly ref struct Apartment
    {
        private readonly bool _uninitialize;

        public Apartment()
        {
            var hr = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
            // RPC_E_CHANGED_MODE means the caller already has a usable apartment.
            if (hr != unchecked((int)0x80010106)) Check(hr);
            _uninitialize = hr >= 0;
        }

        public void Dispose()
        {
            if (_uninitialize) CoUninitialize();
        }
    }

    internal readonly ref struct ComPointer(nint pointer)
    {
        public nint Pointer { get; } = pointer;
        public nint Slot(int slot) => (*(nint**)Pointer)[slot];

        public void Dispose()
        {
            if (Pointer != 0) Marshal.Release(Pointer);
        }
    }

    private readonly ref struct Bstr(string text)
    {
        public nint Value { get; } = Marshal.StringToBSTR(text);
        public void Dispose() => Marshal.FreeBSTR(Value);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint coInit);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);
    [DllImport("ole32.dll")]
    private static extern int CoSetProxyBlanket(nint proxy, uint authentication, uint authorization, nint principal,
        uint authenticationLevel, uint impersonationLevel, nint identity, uint capabilities);
}
