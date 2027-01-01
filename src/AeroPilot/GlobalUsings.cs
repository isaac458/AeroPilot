// The WindowsDesktop (WinForms) implicit-usings set does NOT include
// System.IO or System.Net.Http (unlike the plain .NET SDK), which broke
// MemoryStream/File/Path/Directory and HttpClient. Declare the common
// namespaces once here instead of per file. Namespaces already in the
// implicit set (System, Collections.Generic, Drawing, Linq,
// Threading.Tasks, Windows.Forms) are not repeated.
global using System.Diagnostics;
global using System.Globalization;
global using System.IO;
global using System.Net.Http;
global using System.Net.WebSockets;
global using System.Runtime.InteropServices;
global using System.Text;
global using System.Text.Json;
global using System.Threading;
