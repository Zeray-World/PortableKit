using System;
using System.Text;
using System.Windows.Forms;

namespace PortableKit.UI
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            try { Application.EnableVisualStyles(); } catch { }
            try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            Application.ThreadException += (s, e) => ShowFatal(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ShowFatal(e.ExceptionObject as Exception);

            try
            {
                Application.Run(new MainForm());
            }
            catch (Exception ex) { ShowFatal(ex); }
        }

        static void ShowFatal(Exception ex)
        {
            if (ex == null) return;
            try
            {
                MessageBox.Show("程序遇到错误：\n\n" + ex.Message + "\n\n" + ex.StackTrace,
                    "便携工坊", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
