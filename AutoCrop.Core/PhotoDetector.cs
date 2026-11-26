namespace AutoCrop.Core;

internal static class PhotoDetector
{
    internal static CropResult Find(byte[] pixels, int width, int height, int sourceWidth, int sourceHeight)
    {
        var rows = Measure(pixels, width, height, horizontal: true, 0, width);
        var top = FindEdge(rows);
        var bottom = FindEdge(Reverse(rows));
        int y1 = top.Position;
        int y2 = height - bottom.Position;
        if (y2 - y1 < height * 0.27)
        {
            if (top.Strength >= bottom.Strength) { y2 = height; bottom = default; }
            else { y1 = 0; top = default; }
        }

        int verticalInset = (y2 - y1) / 12;
        var columns = Measure(pixels, width, height, horizontal: false, y1 + verticalInset, y2 - verticalInset);
        var left = FindEdge(columns, side: true);
        var right = FindEdge(Reverse(columns), side: true);
        int x1 = left.Position;
        int x2 = width - right.Position;
        bool hasHorizontal = top.Position != 0 || bottom.Position != 0;
        bool hasSides = left.Position != 0 && right.Position != 0;
        // An isolated vertical line inside a photo is weak evidence of an inset frame.
        if (!hasSides || x2 - x1 < width * 0.55)
        {
            x1 = 0;
            x2 = width;
            left = right = default;
        }

        bool review = (top.Position == 0) != (bottom.Position == 0)
            || new[] { top, bottom, left, right }.Any(edge => edge.Position != 0 && edge.Uncertain);
        var regions = new List<CropRect>();
        review |= Split(pixels, width, new(x1, y1, x2 - x1, y2 - y1), regions, 0);
        if (regions.Count == 1 && !hasHorizontal && x1 == 0 && x2 == width)
            return new(sourceWidth, sourceHeight, [], DetectionStatus.NoBoundary,
                "No reliable photo boundary found. Draw a crop if needed.");

        var crops = regions.OrderBy(region => region.Y).ThenBy(region => region.X).Select(region =>
        {
            int left = (int)Math.Round(region.X * (double)sourceWidth / width);
            int top = (int)Math.Round(region.Y * (double)sourceHeight / height);
            int right = (int)Math.Round(region.Right * (double)sourceWidth / width);
            int bottom = (int)Math.Round(region.Bottom * (double)sourceHeight / height);
            return new CropRect(left, top, right - left, bottom - top);
        }).ToArray();
        return new(sourceWidth, sourceHeight, crops,
            review ? DetectionStatus.Review : DetectionStatus.Detected,
            review ? "One or more edges are uncertain. Check the crops before export."
                : crops.Length == 1 ? "Photo boundary detected." : $"{crops.Length} photo regions detected.");
    }

    private readonly record struct Line(double Texture, double Seam);
    private readonly record struct Edge(int Position, double Strength, bool Uncertain);
    private readonly record struct Divider(int Start, int End, double Strength, bool Uncertain);

    private static bool Split(byte[] pixels, int width, CropRect area, List<CropRect> regions, int depth)
    {
        if (depth == 4 || area.Width < 28 || area.Height < 28)
        {
            regions.Add(area);
            return false;
        }

        var rows = Measure(pixels, width, area.Height, true, area.X, area.Right, area.Y);
        var columns = Measure(pixels, width, 0, false, area.Y, area.Bottom, area.X, area.Width);
        var horizontal = FindDivider(rows);
        var vertical = FindDivider(columns);
        if (horizontal.Strength == 0 && vertical.Strength == 0)
        {
            regions.Add(area);
            return false;
        }

        bool across = horizontal.Strength >= vertical.Strength;
        var divider = across ? horizontal : vertical;
        CropRect first = across ? area with { Height = divider.Start } : area with { Width = divider.Start };
        CropRect second = across
            ? area with { Y = area.Y + divider.End, Height = area.Height - divider.End }
            : area with { X = area.X + divider.End, Width = area.Width - divider.End };
        bool firstReview = Split(pixels, width, first, regions, depth + 1);
        bool secondReview = Split(pixels, width, second, regions, depth + 1);
        return divider.Uncertain || firstReview || secondReview;
    }

    private static Divider FindDivider(Line[] lines)
    {
        int count = lines.Length;
        int first = Math.Max(34, (int)(count * .23));
        int last = count - first;
        int window = Math.Clamp(count / 20, 5, 15);
        var best = default(Divider);
        for (int start = first; start < last; start++)
        {
            if (lines[start].Texture > 1.15) continue;
            int end = start + 1;
            while (end < last && lines[end].Texture <= 1.15) end++;
            if (end - start >= 2 && end - start <= count * .20)
            {
                int left = StrongestSeam(lines, start);
                int right = StrongestSeam(lines, end);
                double before = MeanTexture(lines, left - window, left - 1);
                double after = MeanTexture(lines, right + 1, right + window);
                double weakerSeam = Math.Min(lines[left].Seam, lines[right].Seam);
                if (right > left && before >= 2.0 && after >= 2.0 && weakerSeam >= 4.0)
                {
                    double strength = Math.Min(weakerSeam, 30) + Math.Min(before, after) + 6;
                    if (strength > best.Strength) best = new(left, right, strength, false);
                }
            }
            start = end - 1;
        }

        if (best.Strength > 0) return best;
        for (int index = first; index <= last; index++)
        {
            double seam = lines[index].Seam;
            if (seam < 25 || seam < lines[index - 2].Seam * 2.8 || seam < lines[index + 2].Seam * 2.8) continue;
            double before = MeanTexture(lines, index - window, index - 1);
            double after = MeanTexture(lines, index + 1, index + window);
            double strength = seam * .45;
            double detailRequired = seam >= 55 ? 1.3 : 2.5;
            if (before >= detailRequired && after >= detailRequired && strength > best.Strength)
                best = new(index, index, strength, true);
        }
        return best;
    }

    private static int StrongestSeam(Line[] lines, int center)
    {
        int best = center;
        for (int index = center - 2; index <= center + 2; index++)
            if (lines[index].Seam > lines[best].Seam) best = index;
        return best;
    }

    private static Line[] Reverse(Line[] lines)
    {
        var reversed = new Line[lines.Length];
        for (int i = 0; i < lines.Length; i++)
            reversed[i] = new(lines[lines.Length - 1 - i].Texture, i == 0 ? 0 : lines[lines.Length - i].Seam);
        return reversed;
    }

    private static Line[] Measure(byte[] pixels, int width, int height, bool horizontal, int from, int to,
        int origin = 0, int? lineCount = null)
    {
        int length = lineCount ?? (horizontal ? height : width);
        int stride = (horizontal ? width : 1) * 4;
        int across = (horizontal ? 1 : width) * 4;
        var result = new Line[length];
        var differences = new double[Math.Max(0, to - from - 2)];
        for (int line = 0; line < length; line++)
        {
            double texture = 0;
            int count = 0;
            for (int cross = from + 1; cross < to - 1; cross++)
            {
                int offset = (origin + line) * stride + cross * across;
                // Fine detail stays low on smooth borders and blurred filler, even across gradients.
                double detail = 0;
                for (int channel = 0; channel < 3; channel++)
                {
                    int p = offset + channel;
                    detail += Math.Abs(2 * pixels[p] - pixels[p - across] - pixels[p + across]);
                }
                texture += Math.Min(detail / 3, 34);
                if (line > 0)
                {
                    differences[count] = (Math.Abs(pixels[offset] - pixels[offset - stride])
                        + Math.Abs(pixels[offset + 1] - pixels[offset + 1 - stride])
                        + Math.Abs(pixels[offset + 2] - pixels[offset + 2 - stride])) / 3.0;
                }
                count++;
            }
            double seam = 0;
            if (line > 0 && count > 0)
            {
                Array.Sort(differences);
                // A real border spans much of the image. Use percentiles to reduce the effect of text.
                seam = differences[count / 2] * 0.75 + differences[count * 7 / 10] * 0.25;
            }
            result[line] = new(count == 0 ? 0 : texture / count, seam);
        }
        return result;
    }

    private static Edge FindEdge(Line[] lines, bool side = false)
    {
        int length = lines.Length;
        int window = Math.Clamp(length / 27, 4, 20);
        int min = Math.Max(3, (int)(length * (side ? .015 : .025)));
        int max = Math.Min(length - window, (int)(length * (side ? .19 : .47)));
        var candidates = new List<(int Position, double Score, double Seam, double Gain)>();
        for (int position = min; position <= max; position++)
        {
            double exterior = MeanTexture(lines, Math.Max(0, position - window - 1), position - 1);
            double interior = MeanTexture(lines, position + 1, Math.Min(length, position + window + 1));
            double gain = interior - exterior;
            double seam = lines[position].Seam;
            double outsideTexture = MeanTexture(lines, 0, position - 1);
            bool smoothInset = side && seam >= 9 && exterior < 0.9 && outsideTexture < 0.6;
            if (!smoothInset && (interior < 1.6 || (gain < 0.8 && exterior > 1.25))) continue;
            if (side && !smoothInset && (exterior > 2.7 || gain < 1.15)) continue;

            double smoothness = Math.Clamp((2.8 - outsideTexture) / 2.8, 0, 1);
            double score = 1.4 * Math.Max(0, gain) + 0.80 * Math.Min(seam, 36) + 4.0 * smoothness;
            score *= Math.Clamp(1.12 - exterior / 15, 0.45, 1);
            if (side) score *= Math.Clamp(1.1 - outsideTexture / 6, 0.3, 1);
            if (seam < 3.0 && gain < 2.2) continue;
            candidates.Add((position, score, seam, gain));
        }

        if (candidates.Count == 0) return default;
        var best = candidates.MaxBy(candidate => candidate.Score);
        if (best.Score < (side ? 6.0 : 7.0)) return default;
        double alternative = candidates.Where(candidate => Math.Abs(candidate.Position - best.Position) > window)
            .Select(candidate => candidate.Score).DefaultIfEmpty().Max();
        bool uncertain = best.Score < 10 || best.Seam < 3 || alternative > best.Score * 0.86;
        return new(best.Position, best.Score, uncertain);
    }

    private static double MeanTexture(Line[] lines, int start, int end)
    {
        double value = 0;
        for (int i = start; i < end; i++) value += lines[i].Texture;
        return value / Math.Max(1, end - start);
    }
}
