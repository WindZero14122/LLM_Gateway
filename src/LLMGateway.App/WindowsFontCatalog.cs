using System.Globalization;
using System.Runtime.InteropServices;

namespace LLMGateway.App;

/// <summary>Enumerates installed Windows font families via DirectWrite without unsafe code.</summary>
internal static class WindowsFontCatalog
{
    private const int DWriteFactoryTypeShared = 0;
    private static readonly Guid FactoryIid = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");

    internal static IReadOnlyList<InstalledWindowsFontFamily> GetInstalledFamilies(
        Action<Exception>? reportError = null)
    {
        IDWriteFactory? factory = null;
        IDWriteFontCollection? collection = null;
        try
        {
            var hr = DWriteCreateFactory(DWriteFactoryTypeShared, in FactoryIid, out factory);
            if (hr < 0 || factory is null)
                return [];

            factory.GetSystemFontCollection(out collection, checkForUpdates: false);
            if (collection is null)
                return [];

            var uiLocale = CultureInfo.CurrentUICulture.Name;
            var familyCount = collection.GetFontFamilyCount();
            var families = new Dictionary<string, InstalledWindowsFontFamily>(StringComparer.OrdinalIgnoreCase);

            for (uint i = 0; i < familyCount; i++)
            {
                IDWriteFontFamily? family = null;
                IDWriteLocalizedStrings? names = null;
                IDWriteFont? firstFont = null;
                try
                {
                    collection.GetFontFamily(i, out family);
                    if (family is null)
                        continue;

                    if (family.GetFontCount() > 0)
                    {
                        family.GetFont(0, out firstFont);
                        if (firstFont is not null && firstFont.IsSymbolFont())
                            continue;
                    }

                    family.GetFamilyNames(out names);
                    if (names is null || names.GetCount() == 0)
                        continue;

                    var canonical = ReadLocalizedString(names, "en-us") ?? ReadStringAt(names, 0);
                    if (!UiTypographyPolicy.IsValidInstalledFontFamilyName(canonical) ||
                        UiTypographyPolicy.IsExcludedSymbolOrIconFamily(canonical))
                    {
                        continue;
                    }

                    canonical = canonical!.Trim();
                    var localized = string.IsNullOrWhiteSpace(uiLocale)
                        ? null
                        : ReadLocalizedString(names, uiLocale);
                    localized = string.IsNullOrWhiteSpace(localized) ? null : localized.Trim();

                    var display = localized is not null &&
                                  !string.Equals(localized, canonical, StringComparison.OrdinalIgnoreCase) &&
                                  !UiTypographyPolicy.IsExcludedSymbolOrIconFamily(localized)
                        ? $"{localized} ({canonical})"
                        : canonical;

                    families.TryAdd(canonical, new InstalledWindowsFontFamily(canonical, display));
                }
                finally
                {
                    ReleaseCom(firstFont);
                    ReleaseCom(names);
                    ReleaseCom(family);
                }
            }

            return families.Values
                .OrderBy(static item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static item => item.CanonicalName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception exception)
        {
            reportError?.Invoke(exception);
            return [];
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(factory);
        }
    }

    private static string? ReadLocalizedString(IDWriteLocalizedStrings names, string localeName)
    {
        names.FindLocaleName(localeName, out var index, out var exists);
        return exists ? ReadStringAt(names, index) : null;
    }

    private static string? ReadStringAt(IDWriteLocalizedStrings names, uint index)
    {
        names.GetStringLength(index, out var length);
        if (length == 0 || length > UiTypographyPolicy.MaxFontFamilyNameLength * 4)
            return null;

        var buffer = new char[length + 1];
        names.GetString(index, buffer, (uint)buffer.Length);
        return new string(buffer, 0, (int)length);
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    [DllImport("dwrite.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DWriteCreateFactory(
        int factoryType,
        in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDWriteFactory factory);

    [ComImport]
    [Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFactory
    {
        void GetSystemFontCollection(
            [MarshalAs(UnmanagedType.Interface)] out IDWriteFontCollection fontCollection,
            [MarshalAs(UnmanagedType.Bool)] bool checkForUpdates);
    }

    [ComImport]
    [Guid("a84cee02-3eea-4eee-a827-87c1a02a0fcc")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFontCollection
    {
        [PreserveSig]
        uint GetFontFamilyCount();

        void GetFontFamily(
            uint index,
            [MarshalAs(UnmanagedType.Interface)] out IDWriteFontFamily fontFamily);
    }

    [ComImport]
    [Guid("da20d8ef-812a-4c43-9802-62ec4abd7add")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFontFamily
    {
        // IDWriteFontList vtable slots (must precede IDWriteFontFamily slots).
        void GetFontCollection(
            [MarshalAs(UnmanagedType.Interface)] out IDWriteFontCollection fontCollection);

        [PreserveSig]
        uint GetFontCount();

        void GetFont(
            uint index,
            [MarshalAs(UnmanagedType.Interface)] out IDWriteFont font);

        void GetFamilyNames(
            [MarshalAs(UnmanagedType.Interface)] out IDWriteLocalizedStrings names);
    }

    [ComImport]
    [Guid("acd16696-8c14-4f5d-877e-fe3fc1d32737")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteFont
    {
        void GetFontFamily(
            [MarshalAs(UnmanagedType.Interface)] out IDWriteFontFamily fontFamily);

        [PreserveSig]
        int GetWeight();

        [PreserveSig]
        int GetStretch();

        [PreserveSig]
        int GetStyle();

        [PreserveSig]
        [return: MarshalAs(UnmanagedType.Bool)]
        bool IsSymbolFont();
    }

    [ComImport]
    [Guid("08256209-099a-4b34-b86d-c22b110e7771")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDWriteLocalizedStrings
    {
        [PreserveSig]
        uint GetCount();

        void FindLocaleName(
            [MarshalAs(UnmanagedType.LPWStr)] string localeName,
            out uint index,
            [MarshalAs(UnmanagedType.Bool)] out bool exists);

        void GetLocaleNameLength(uint index, out uint length);

        void GetLocaleName(
            uint index,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 2)] char[] localeName,
            uint size);

        void GetStringLength(uint index, out uint length);

        void GetString(
            uint index,
            [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 2)] char[] stringBuffer,
            uint size);
    }
}
