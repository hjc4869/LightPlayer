using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LightStudio.MediaLibraryCore.Tools;

static public class StringExtensions
{
    static private int Min(int a, int b, int c)
    {
        int ret = a;
        if (b < ret)
            ret = b;
        if (c < ret)
            ret = c;
        return ret;
    }

    static public double Similarity(this string original, string target)
    {
        original ??= string.Empty;
        target ??= string.Empty;
        int row = original.Length + 1, column = target.Length + 1;
        Span<int> rows = column <= 256 ? stackalloc int[2 * column] : new int[2 * column];
        var previous = rows[..column];
        var current = rows[column..];
        for (var i = 0; i < column; i++)
        {
            previous[i] = i;
        }

        var cost = 0;
        for (var i = 1; i < row; i++)
        {
            current[0] = i;
            for (var j = 1; j < column; j++)
            {
                if (original[i - 1] == target[j - 1])
                    cost = 0;
                else
                    cost = 1;
                current[j] = Min(previous[j] + 1, current[j - 1] + 1, previous[j - 1] + cost);
            }

            var completed = current;
            current = previous;
            previous = completed;
        }

        double length = row > column ? row : column;
        return 1 - previous[column - 1] / length;
    }
}