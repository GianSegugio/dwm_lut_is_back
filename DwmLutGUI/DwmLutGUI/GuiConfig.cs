using System;
using System.IO;
using System.Xml.Linq;

namespace DwmLutGUI
{
    internal static class GuiConfig
    {
        internal const string ThemeAttribute = "theme_mode";
        private static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.xml");

        private static XDocument Load()
        {
            try
            {
                using (var stream = File.OpenRead(FilePath))
                    return XDocument.Load(stream);
            }
            catch (FileNotFoundException) { return null; }
        }

        internal static XElement Read()
        {
            try { using (SharedFileLock.Configuration()) return Load()?.Root; }
            catch (Exception ex)
            {
                GuiDiag.LogError("Read config.xml", ex);
                return null;
            }
        }

        // Each writer edits only its own settings on the latest document.
        // Returning false from edit leaves an already-current file untouched.
        internal static XElement Update(Func<XElement, bool> edit)
        {
            using (SharedFileLock.Configuration())
            {
                var existing = Load();
                var document = existing ?? new XDocument(new XElement("monitors"));
                if (edit(document.Root)) Save(document, existing != null);
                return document.Root;
            }
        }

        private static void Save(XDocument document, bool replace)
        {
            var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream) document.Save(stream);
                if (replace) File.Replace(temp, FilePath, null);
                else File.Move(temp, FilePath);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) { GuiDiag.LogError("Remove temporary config file", ex); }
            }
        }
    }
}
