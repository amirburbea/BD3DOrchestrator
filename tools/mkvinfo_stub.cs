// Minimal immediate-exit stub for mkvinfo.exe so BD3D2MK3D skips scanning the entire MKV.
// Build: C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe /nologo /optimize+ /target:exe /platform:anycpu /out:tools\mkvinfo.exe tools\mkvinfo_stub.cs

internal static class MkvInfoStub
{
    private static int Main()
    {
        return 0;
    }
}
