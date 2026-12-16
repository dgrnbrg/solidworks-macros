using System.Reflection;
using System.Runtime.InteropServices;

[assembly: AssemblyTitle("SolidWorksMcpServer")]
[assembly: AssemblyDescription("64-bit Model Context Protocol (MCP) stdio server for SOLIDWORKS 2026 COM automation and shop DFM.")]
[assembly: AssemblyConfiguration("")]
[assembly: AssemblyCompany("Shop CAD Automation")]
[assembly: AssemblyProduct("SolidWorksMcpServer")]
// Unique build-time AssemblyVersion ("1.0.*") prevents .NET Framework 4.x CLR Fusion
// from binding hot-reloaded DynamicSwScript assemblies in SwMcpTrampolineAddin to a
// previously byte-loaded SolidWorksMcpServer 1.0.0.0 instance in SLDWORKS.exe's AppDomain.
[assembly: AssemblyVersion("1.0.*")]
[assembly: ComVisible(false)]
