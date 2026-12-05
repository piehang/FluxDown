using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace FluxCli
{
    /// <summary>
    /// Synchronous Console-subsystem launcher (`flux.exe`) for `FluxDown.exe`.
    /// Lets PowerShell / CMD / scripts wait synchronously and capture UTF-8 stdout/stderr
    /// cleanly while keeping `FluxDown.exe` a flicker-free Windows GUI binary.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string baseDir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string targetExe = Path.Combine(baseDir, "FluxDown.exe");
            if (!File.Exists(targetExe))
            {
                Console.Error.WriteLine("FluxDown.exe not found next to flux.exe: " + targetExe);
                return 1;
            }

            if (args.Length == 0)
            {
                // Launch GUI asynchronously without blocking terminal
                Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });
                return 0;
            }

            string joinedArgs = JoinArgs(args);
            var psi = new ProcessStartInfo
            {
                FileName = targetExe,
                Arguments = joinedArgs,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = Console.IsInputRedirected,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var proc = Process.Start(psi))
            {
                if (proc == null) return 1;

                Thread tOut = new Thread(() => CopyStream(proc.StandardOutput.BaseStream, Console.OpenStandardOutput())) { IsBackground = true };
                Thread tErr = new Thread(() => CopyStream(proc.StandardError.BaseStream, Console.OpenStandardError())) { IsBackground = true };
                tOut.Start();
                tErr.Start();

                if (psi.RedirectStandardInput)
                {
                    Thread tIn = new Thread(() =>
                    {
                        try
                        {
                            CopyStream(Console.OpenStandardInput(), proc.StandardInput.BaseStream);
                            proc.StandardInput.Close();
                        }
                        catch { }
                    }) { IsBackground = true };
                    tIn.Start();
                }

                proc.WaitForExit();
                tOut.Join(2000);
                tErr.Join(2000);
                return proc.ExitCode;
            }
        }

        private static void CopyStream(Stream src, Stream dst)
        {
            try
            {
                byte[] buf = new byte[8192];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n);
                    dst.Flush();
                }
            }
            catch { }
        }

        private static string JoinArgs(string[] args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string a = args[i] ?? "";
                if (a.Length == 0 || a.IndexOfAny(new char[] { ' ', '\t', '"' }) >= 0)
                {
                    sb.Append('"');
                    int backslashes = 0;
                    for (int j = 0; j < a.Length; j++)
                    {
                        char c = a[j];
                        if (c == '\\')
                        {
                            backslashes++;
                        }
                        else if (c == '"')
                        {
                            sb.Append('\\', backslashes * 2 + 1);
                            sb.Append('"');
                            backslashes = 0;
                        }
                        else
                        {
                            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                            sb.Append(c);
                        }
                    }
                    if (backslashes > 0) sb.Append('\\', backslashes * 2);
                    sb.Append('"');
                }
                else
                {
                    sb.Append(a);
                }
            }
            return sb.ToString();
        }
    }
}
