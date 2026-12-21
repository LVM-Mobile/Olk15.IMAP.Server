internal sealed class DependencyStamp<T>(IEnumerable<KeyValuePair<string, T>> metadata)
{
    private readonly KeyValuePair<string, T>[] dependencies = metadata.ToArray();

    internal bool Matches(Func<string, T> read)
    {
        if (dependencies.Length == 0) return false;
        try
        {
            foreach (var dependency in dependencies)
                if (!EqualityComparer<T>.Default.Equals(read(dependency.Key), dependency.Value))
                    return false;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
