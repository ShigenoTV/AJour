using System.Collections;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

// Les DLL natives ne sont cherchées que dans System32 : un programme élevé ne doit
// jamais charger une DLL déposée à côté de lui (dossier Téléchargements par exemple).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AJour;

/// <summary>
/// Petit client COM « à liaison tardive » (IDispatch), équivalent de ce que fait PowerShell
/// ou VBScript. Il sert à la fois pour WMI (WbemScripting) et Windows Update (Microsoft.Update).
///
/// Pourquoi ne pas utiliser « dynamic » ou System.Management ? Les deux reposent sur l'interop
/// COM intégrée au runtime, incompatible avec le trimming et Native AOT.
/// </summary>
internal sealed unsafe partial class ComObject : IDisposable
{
    private const int DispidNewEnum = -4;
    private const int DispidPropertyPut = -3;
    private const ushort FlagMethodOrGet = 1 | 2; // DISPATCH_METHOD | DISPATCH_PROPERTYGET
    private const ushort FlagPropertyPut = 4;
    private const int DispEException = unchecked((int)0x80020009);
    private const int DispETypeMismatch = unchecked((int)0x80020005);

    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidEnumVariant = new("00020404-0000-0000-C000-000000000046");

    private nint _ptr;

    /// <summary>Prend possession du pointeur (aucun AddRef).</summary>
    private ComObject(nint ptr) => _ptr = ptr;

    public static ComObject Create(string progId)
    {
        Check(CLSIDFromProgID(progId, out Guid clsid), $"Composant COM introuvable : {progId}");
        // 5 = CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER
        Check(CoCreateInstance(clsid, 0, 5, IidDispatch, out nint ptr), $"Création de {progId} impossible");
        return new ComObject(ptr);
    }

    /// <summary>Lit une propriété ou appelle une méthode. Un NULL COM devient null.</summary>
    public object? Call(string name, params object?[] args) =>
        Invoke(name, GetDispId(name), FlagMethodOrGet, args);

    /// <summary>Comme <see cref="Call"/>, pour un membre qui doit renvoyer un objet COM.</summary>
    public ComObject CallObject(string name, params object?[] args) =>
        Call(name, args) as ComObject
        ?? throw new InvalidOperationException($"« {name} » n'a pas renvoyé d'objet COM.");

    public void Set(string name, object? value) =>
        Invoke(name, GetDispId(name), FlagPropertyPut, [value]);

    /// <summary>Lecture tolérante : propriété absente, nulle ou en erreur =&gt; null.</summary>
    public object? TryGet(string name)
    {
        try { return Call(name); }
        catch (COMException) { return null; }
    }

    public string? TryGetString(string name) =>
        TryGet(name)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>
    /// Parcourt une collection COM. Chaque élément est libéré dès l'itération suivante,
    /// sauf si <paramref name="keepAlive"/> vaut true (l'appelant doit alors le libérer).
    /// </summary>
    public IEnumerable<ComObject> Items(bool keepAlive = false)
    {
        using var enumerator = new VariantEnumerator(this);
        while (enumerator.MoveNext())
        {
            if (enumerator.Current is not ComObject item) continue;
            try { yield return item; }
            finally { if (!keepAlive) item.Dispose(); }
        }
    }

    public void Dispose()
    {
        nint ptr = Interlocked.Exchange(ref _ptr, 0);
        if (ptr != 0) Marshal.Release(ptr);
        GC.SuppressFinalize(this);
    }

    // Pas de finaliseur : les objets sont libérés sur le thread STA qui les a créés,
    // jamais depuis le thread du ramasse-miettes.

    // ---- Mécanique IDispatch -------------------------------------------------------------

    private nint Ptr => _ptr != 0 ? _ptr : throw new ObjectDisposedException(nameof(ComObject));

    private int GetDispId(string name)
    {
        nint self = Ptr;
        // Emplacement 5 de la vtable IDispatch : GetIDsOfNames
        var getIds = (delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, uint, int*, int>)(*(void***)self)[5];
        Guid empty = Guid.Empty;
        int dispId = 0;
        fixed (char* pName = name)
        {
            char* p = pName;
            Check(getIds(self, &empty, &p, 1, 0, &dispId), $"Membre COM inconnu : {name}");
        }
        return dispId;
    }

    private object? Invoke(string name, int dispId, ushort flags, object?[] args)
    {
        nint self = Ptr;
        // Emplacement 6 de la vtable IDispatch : Invoke
        var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispParams*, ComVariant*, ExcepInfo*, uint*, int>)(*(void***)self)[6];

        var native = new ComVariant[args.Length];
        ComVariant result = default;
        ExcepInfo info = default;
        Guid empty = Guid.Empty;
        int putId = DispidPropertyPut;
        try
        {
            // IDispatch attend les arguments dans l'ordre inverse.
            for (int i = 0; i < args.Length; i++) native[args.Length - 1 - i] = ToVariant(args[i]);

            int hr;
            fixed (ComVariant* pArgs = native)
            {
                var parameters = new DispParams { Args = pArgs, Count = (uint)args.Length };
                if (flags == FlagPropertyPut)
                {
                    parameters.NamedArgs = &putId;
                    parameters.NamedCount = 1;
                }
                uint badArg = 0;
                hr = invoke(self, dispId, &empty, 0, flags, &parameters,
                            flags == FlagPropertyPut ? null : &result, &info, &badArg);
            }

            if (hr == DispEException)
            {
                string? detail = info.Description != 0 ? Marshal.PtrToStringBSTR(info.Description) : null;
                int code = info.SCode != 0 ? info.SCode : hr;
                throw new COMException($"{name} : {detail?.Trim() ?? "erreur"} (0x{code:X8})", code);
            }
            Check(hr, $"Appel COM « {name} » en échec");
            return FromVariant(ref result);
        }
        finally
        {
            result.Dispose();
            for (int i = 0; i < native.Length; i++) native[i].Dispose();
            Marshal.FreeBSTR(info.Source);
            Marshal.FreeBSTR(info.Description);
            Marshal.FreeBSTR(info.HelpFile);
        }
    }

    private static ComVariant ToVariant(object? value)
    {
        switch (value)
        {
            case null: return ComVariant.Null;
            case string s: return ComVariant.Create(s);
            case int i: return ComVariant.Create(i);
            case bool b: return ComVariant.Create(b);
            case ComObject o:
                Marshal.AddRef(o.Ptr); // Rendu par ComVariant.Dispose
                return ComVariant.CreateRaw(VarEnum.VT_DISPATCH, o.Ptr);
            default: throw new NotSupportedException($"Type d'argument COM non géré : {value.GetType()}");
        }
    }

    private static object? FromVariant(ref ComVariant v)
    {
        VarEnum type = v.VarType;
        if ((type & VarEnum.VT_ARRAY) != 0) return ReadStringArray(v.GetRawDataRef<nint>(), type & ~VarEnum.VT_ARRAY);
        switch (type)
        {
            case VarEnum.VT_EMPTY or VarEnum.VT_NULL: return null;
            case VarEnum.VT_BSTR: return v.As<string>();
            case VarEnum.VT_BOOL: return v.GetRawDataRef<short>() != 0;
            case VarEnum.VT_I2: return (int)v.GetRawDataRef<short>();
            case VarEnum.VT_UI1: return (int)v.GetRawDataRef<byte>();
            case VarEnum.VT_I4 or VarEnum.VT_INT or VarEnum.VT_ERROR: return v.GetRawDataRef<int>();
            case VarEnum.VT_UI4 or VarEnum.VT_UINT: return (long)v.GetRawDataRef<uint>();
            case VarEnum.VT_DATE: return DateTime.FromOADate(v.GetRawDataRef<double>());
            case VarEnum.VT_DECIMAL: return v.As<decimal>();
            case VarEnum.VT_DISPATCH or VarEnum.VT_UNKNOWN:
                nint raw = v.GetRawDataRef<nint>();
                if (raw == 0) return null;
                Check(Marshal.QueryInterface(raw, in IidDispatch, out nint dispatch), "Objet COM sans IDispatch");
                return new ComObject(dispatch);
            default: throw new NotSupportedException($"Type COM non géré : {type}");
        }
    }

    /// <summary>Lit un tableau WMI (HardwareID, CompatibleID...) sous forme de chaînes.</summary>
    private static string[] ReadStringArray(nint array, VarEnum elementType)
    {
        if (array == 0 || elementType is not (VarEnum.VT_VARIANT or VarEnum.VT_BSTR)) return [];
        Check(SafeArrayGetLBound(array, 1, out int low), "Tableau COM illisible");
        Check(SafeArrayGetUBound(array, 1, out int high), "Tableau COM illisible");
        var items = new List<string>();
        for (int i = low; i <= high; i++)
        {
            if (elementType == VarEnum.VT_BSTR)
            {
                nint bstr = 0;
                Check(SafeArrayGetElement(array, i, &bstr), "Élément de tableau COM illisible");
                if (bstr != 0) items.Add(Marshal.PtrToStringBSTR(bstr));
                Marshal.FreeBSTR(bstr);
            }
            else
            {
                ComVariant element = default;
                Check(SafeArrayGetElement(array, i, &element), "Élément de tableau COM illisible");
                try { if (FromVariant(ref element) is string text) items.Add(text); }
                finally { element.Dispose(); }
            }
        }
        return [.. items];
    }

    private static void Check(int hr, string message)
    {
        if (hr < 0) throw new COMException($"{message} (0x{hr:X8})", hr);
    }

    /// <summary>Énumérateur basé sur IEnumVARIANT (la propriété cachée _NewEnum).</summary>
    private sealed class VariantEnumerator : IEnumerator, IDisposable
    {
        private nint _enum;

        public VariantEnumerator(ComObject collection)
        {
            nint self = collection.Ptr;
            var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispParams*, ComVariant*, ExcepInfo*, uint*, int>)(*(void***)self)[6];
            Guid empty = Guid.Empty;
            DispParams none = default;
            ComVariant result = default;
            Check(invoke(self, DispidNewEnum, &empty, 0, FlagMethodOrGet, &none, &result, null, null), "Collection COM non énumérable");
            try
            {
                nint raw = result.GetRawDataRef<nint>();
                if (raw == 0) throw new COMException("Collection COM vide de tout énumérateur");
                Check(Marshal.QueryInterface(raw, in IidEnumVariant, out _enum), "Collection COM non énumérable");
            }
            finally { result.Dispose(); }
        }

        public object? Current { get; private set; }

        public bool MoveNext()
        {
            // Emplacement 3 de la vtable IEnumVARIANT : Next
            var next = (delegate* unmanaged[Stdcall]<nint, uint, ComVariant*, uint*, int>)(*(void***)_enum)[3];
            ComVariant item = default;
            uint fetched = 0;
            int hr = next(_enum, 1, &item, &fetched);
            try
            {
                // Une requête WMI invalide n'échoue qu'ici, à la première lecture.
                Check(hr, "Lecture de la collection COM interrompue");
                if (hr != 0 || fetched == 0) return false;
                Current = FromVariant(ref item);
                return true;
            }
            finally { item.Dispose(); }
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
            nint ptr = Interlocked.Exchange(ref _enum, 0);
            if (ptr != 0) Marshal.Release(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispParams
    {
        public ComVariant* Args;
        public int* NamedArgs;
        public uint Count;
        public uint NamedCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExcepInfo
    {
        public ushort Code, Reserved;
        public nint Source, Description, HelpFile;
        public uint HelpContext;
        public nint Reserved2, DeferredFillIn;
        public int SCode;
    }

    [LibraryImport("ole32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CLSIDFromProgID(string progId, out Guid clsid);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayGetLBound(nint array, uint dimension, out int bound);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayGetUBound(nint array, uint dimension, out int bound);

    [LibraryImport("oleaut32.dll")]
    private static partial int SafeArrayGetElement(nint array, in int index, void* value);
}

/// <summary>Accès WMI minimal, bâti sur <see cref="ComObject"/>.</summary>
internal static class Wmi
{
    public static ComObject Connect(string ns)
    {
        using var locator = ComObject.Create("WbemScripting.SWbemLocator");
        return locator.CallObject("ConnectServer", ".", ns);
    }

    /// <summary>Exécute une requête WQL. Chaque objet n'est valable que durant son itération.</summary>
    public static IEnumerable<ComObject> Query(ComObject services, string wql)
    {
        // 48 = retour immédiat + lecture en avant seulement (rapide, peu de mémoire).
        using var set = services.CallObject("ExecQuery", wql, "WQL", 48);
        foreach (var item in set.Items()) yield return item;
    }
}
