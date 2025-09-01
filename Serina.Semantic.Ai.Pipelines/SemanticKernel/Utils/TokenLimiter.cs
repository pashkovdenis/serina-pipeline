using SharpToken;

namespace Serina.Semantic.Ai.Pipelines.SemanticKernel.Utils
{
    public enum TrimStrategy
    {
        FromStart,   // отрезать начало, оставить хвост
        FromEnd,     // отрезать хвост, оставить голову
        FromMiddle,  // вырезать середину, оставить голову и хвост
        Balanced     // голова+хвост с долей headRatio
    }

    public class TokenLimiter
    {
        private readonly GptEncoding _enc;

        public TokenLimiter(string encoding = "cl100k_base") // GPT-4o, GPT-4-Turbo, 3.5-Turbo
        {
            _enc = GptEncoding.GetEncoding(encoding);
        }

        public int CountTokens(string text) => _enc.Encode(text).Count;

        public string EnsureWithinLimit(
            string text,
            int maxTokens,
            TrimStrategy strategy = TrimStrategy.FromEnd,
            double headRatio = 0.6)
        {
            if (string.IsNullOrEmpty(text) || maxTokens <= 0) return string.Empty;

            var tokens = _enc.Encode(text);
            if (tokens.Count <= maxTokens) return text;

            IReadOnlyList<int> trimmed = strategy switch
            {
                TrimStrategy.FromStart => tokens.Skip(tokens.Count - maxTokens).ToArray(),
                TrimStrategy.FromEnd => tokens.Take(maxTokens).ToArray(),
                TrimStrategy.FromMiddle => SliceFromMiddle(tokens, maxTokens, headRatio),
                TrimStrategy.Balanced => SliceBalanced(tokens, maxTokens, headRatio),
                _ => tokens.Take(maxTokens).ToArray()
            };

            return _enc.Decode(trimmed.ToArray());
        }

        private static IReadOnlyList<int> SliceFromMiddle(IReadOnlyList<int> tks, int max, double headRatio)
        {
            headRatio = Clamp01(headRatio);
            int headCount = (int)(max * headRatio / 2); // половина головы
            int tailCount = max - headCount * 2;

            var head = tks.Take(headCount);
            var middle = tks.Skip(headCount).Take(tailCount);
            var tail = tks.Skip(Math.Max(0, tks.Count - headCount));

            return head.Concat(middle).Concat(tail).Take(max).ToArray();
        }

        private static IReadOnlyList<int> SliceBalanced(IReadOnlyList<int> tks, int max, double headRatio)
        {
            headRatio = Clamp01(headRatio);
            int headCount = (int)(max * headRatio);
            int tailCount = max - headCount;

            var head = tks.Take(headCount);
            var tail = tks.Skip(Math.Max(0, tks.Count - tailCount));

            return head.Concat(tail).Take(max).ToArray();
        }

        private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
    }
}
