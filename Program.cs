namespace AutoPack;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => MessageBox.Show(e.Exception.Message, "自动打包", MessageBoxButtons.OK, MessageBoxIcon.Error);
        Application.Run(new MainForm(args.Where(File.Exists).ToArray()));
    }
}
