using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace OtakKvm.Service.Tests;

/// <summary>
/// The application manifest embedded in the agent's exe (#37). PerMonitorV2
/// DPI awareness puts the low-level hook's points, the monitor rectangles
/// and <c>SetCursorPos</c> in the same physical pixels at any display
/// scaling; Windows ignores the setting unless its element is in the right
/// namespace, so the test matches namespaces exactly.
/// </summary>
public sealed class ServiceManifestTests
{
    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020;
    private static readonly IntPtr RT_MANIFEST = 24;
    private static readonly IntPtr CREATEPROCESS_MANIFEST_RESOURCE_ID = 1;

    private static readonly XNamespace WindowsSettings2005 = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
    private static readonly XNamespace WindowsSettings2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";

    [Fact]
    public void TheServiceExe_DeclaresPerMonitorV2_AndRunsAsInvoker()
    {
        var manifest = ReadManifest(Path.Combine(AppContext.BaseDirectory, "OtakKvm.Service.exe"));

        manifest.Descendants(WindowsSettings2016 + "dpiAwareness").ShouldHaveSingleItem().Value.Trim().ShouldBe("PerMonitorV2");
        manifest.Descendants(WindowsSettings2005 + "dpiAware").ShouldHaveSingleItem().Value.Trim().ShouldBe("true/pm");
        manifest.Descendants().Where(e => e.Name.LocalName == "requestedExecutionLevel").ShouldHaveSingleItem()
            .Attribute("level")!.Value.ShouldBe("asInvoker");
    }

    private static XDocument ReadManifest(string path)
    {
        File.Exists(path).ShouldBeTrue(path);
        var module = LoadLibraryExW(path, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (module == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), path);
        }

        try
        {
            var resource = FindResourceW(module, CREATEPROCESS_MANIFEST_RESOURCE_ID, RT_MANIFEST);
            resource.ShouldNotBe(IntPtr.Zero, "no manifest resource in " + path);
            var size = SizeofResource(module, resource);
            var data = LockResource(LoadResource(module, resource));
            data.ShouldNotBe(IntPtr.Zero);
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            using var stream = new MemoryStream(bytes);
            return XDocument.Load(stream);
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hLibModule);
}
