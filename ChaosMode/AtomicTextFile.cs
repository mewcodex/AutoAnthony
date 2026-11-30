namespace AutoAnthony;

internal static class AtomicTextFile
{
    internal static void Write(string path, string text)
    {
        // Stage beside the destination so replacement is a rename on the same filesystem.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            // A cleanup failure must not replace the original write error.
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
