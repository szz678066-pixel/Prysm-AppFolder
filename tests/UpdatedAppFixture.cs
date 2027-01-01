using System;
using System.IO;
using System.Threading;

static class UpdatedAppFixture
{
    static int Main(string[] args)
    {
        if (args.Length != 1) return 2;
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(args[0]));
            Directory.CreateDirectory(dir);
            for (int i = 0; i < 20; i++)
            {
                try { File.WriteAllText(args[0], "launched=" + Environment.Version + "\r\n"); return 0; }
                catch (IOException) { Thread.Sleep(50); }
            }
            return 3;
        }
        catch { return 4; }
    }
}
