namespace LagerAlt.Api;

public static class Program
{
    public static void Main(string[] args)
    {
        var label = "Please select a record from the list";
        if (args.Length > 0 && label.Length > 0)
        {
            Console.WriteLine(label);
        }
    }
}
