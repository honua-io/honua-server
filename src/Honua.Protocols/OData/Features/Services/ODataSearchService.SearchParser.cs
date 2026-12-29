// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataSearchService
{
    internal static List<List<(string term, bool isNegated, bool isPhrase)>> ParseSearchExpression(string search)
    {
        var tokens = TokenizeSearchExpression(search);
        if (tokens.Length == 0)
        {
            throw new ArgumentException("Invalid $search expression: search query cannot be empty.");
        }

        const int maxDepth = 32;
        var parser = new SearchExpressionParser(tokens);
        var expression = parser.ParseOr(0);
        if (!parser.AtEnd)
        {
            throw new ArgumentException("Invalid $search expression: unexpected closing parenthesis.");
        }

        return ExpandSearchDnf(expression, maxDepth);
    }

    private static string[] TokenizeSearchExpression(string search)
    {
        var tokens = new List<string>();
        var index = 0;
        while (index < search.Length)
        {
            if (char.IsWhiteSpace(search[index]))
            {
                index++;
                continue;
            }

            if (search[index] is '(' or ')')
            {
                tokens.Add(search[index].ToString());
                index++;
                continue;
            }

            if (search[index] == '"')
            {
                var (phrase, nextIndex) = ReadQuotedSearchToken(search, index);
                tokens.Add(phrase);
                index = nextIndex;
                continue;
            }

            var (word, wordEnd) = ReadUnquotedSearchToken(search, index);
            tokens.Add(word);
            index = wordEnd;
        }

        return tokens.ToArray();
    }

    private static (string Token, int NextIndex) ReadQuotedSearchToken(string search, int start)
    {
        var end = search.IndexOf('"', start + 1);
        if (end < 0)
        {
            throw new ArgumentException("Invalid $search expression: unterminated quoted phrase.");
        }

        if (string.IsNullOrWhiteSpace(search[(start + 1)..end]))
        {
            throw new ArgumentException("Invalid $search expression: empty quoted phrase is not allowed.");
        }

        return (search[start..(end + 1)], end + 1);
    }

    private static (string Token, int NextIndex) ReadUnquotedSearchToken(string search, int start)
    {
        var end = start;
        while (end < search.Length && !char.IsWhiteSpace(search[end]) && search[end] is not ('(' or ')'))
        {
            if (search[end] == '"')
            {
                throw new ArgumentException("Invalid $search expression: unexpected quote character.");
            }

            end++;
        }

        return (search[start..end], end);
    }

    private abstract record SearchNode;
    private sealed record SearchTermNode(string Term) : SearchNode
    {
        public bool IsNegated { get; init; }
        public bool IsPhrase { get; init; }
    }
    private sealed record SearchAndNode(SearchNode Left, SearchNode Right) : SearchNode;
    private sealed record SearchOrNode(SearchNode Left, SearchNode Right) : SearchNode;

    private sealed class SearchExpressionParser(string[] tokens)
    {
        private const int MaxDepth = 32;
        private int _index;
        public bool AtEnd => _index >= tokens.Length;

        public SearchNode ParseOr(int depth)
        {
            EnsureDepth(depth);
            var left = ParseAnd(depth + 1);
            while (MatchKeyword("OR"))
            {
                left = new SearchOrNode(left, ParseAnd(depth + 1));
            }

            return left;
        }

        private SearchNode ParseAnd(int depth)
        {
            EnsureDepth(depth);
            var left = ParseUnary(depth + 1);
            while (!AtEnd && !Peek(")") && !PeekKeyword("OR"))
            {
                MatchKeyword("AND");
                left = new SearchAndNode(left, ParseUnary(depth + 1));
            }

            return left;
        }

        private SearchNode ParseUnary(int depth)
        {
            EnsureDepth(depth);
            return MatchKeyword("NOT")
                ? NegateNode(ParseUnary(depth + 1), depth + 1)
                : ParsePrimary(depth + 1);
        }

        private SearchNode ParsePrimary(int depth)
        {
            EnsureDepth(depth);
            if (AtEnd)
            {
                throw new ArgumentException("Invalid $search expression: expected search term.");
            }

            var token = tokens[_index++];
            if (token == "(")
            {
                var inner = ParseOr(depth + 1);
                if (!Match(")"))
                {
                    throw new ArgumentException("Invalid $search expression: missing closing parenthesis.");
                }

                return inner;
            }

            if (token == ")" || token.Equals("AND", StringComparison.OrdinalIgnoreCase) || token.Equals("OR", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Invalid $search expression: unexpected token '{token}'.");
            }

            var isPhrase = token.Length >= 2 && token.StartsWith('"') && token.EndsWith('"');
            var term = isPhrase ? token[1..^1] : token;
            if (string.IsNullOrWhiteSpace(term) || term.Length > MaxSearchTermLength)
            {
                throw new ArgumentException(
                    $"$search term must be non-empty and at most {MaxSearchTermLength} characters.");
            }

            return new SearchTermNode(term) { IsPhrase = isPhrase };
        }

        private static void EnsureDepth(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ArgumentException($"$search expression exceeds maximum nesting depth of {MaxDepth}.");
            }
        }

        private bool MatchKeyword(string keyword)
        {
            if (!PeekKeyword(keyword))
            {
                return false;
            }

            _index++;
            return true;
        }

        private bool Match(string literal)
        {
            if (!Peek(literal))
            {
                return false;
            }

            _index++;
            return true;
        }

        private bool PeekKeyword(string keyword) => !AtEnd && tokens[_index].Equals(keyword, StringComparison.OrdinalIgnoreCase);
        private bool Peek(string literal) => !AtEnd && tokens[_index] == literal;
    }

    private static SearchNode NegateNode(SearchNode node, int depth)
    {
        if (depth > 64)
        {
            throw new ArgumentException("$search expression exceeds maximum negation depth.");
        }

        return node switch
        {
            SearchTermNode term => term with { IsNegated = !term.IsNegated },
            SearchAndNode and => new SearchOrNode(NegateNode(and.Left, depth + 1), NegateNode(and.Right, depth + 1)),
            SearchOrNode or => new SearchAndNode(NegateNode(or.Left, depth + 1), NegateNode(or.Right, depth + 1)),
            _ => throw new ArgumentException("Invalid $search expression.")
        };
    }

    private static List<List<(string term, bool isNegated, bool isPhrase)>> ExpandSearchDnf(SearchNode node, int remainingDepth)
    {
        if (remainingDepth < 0)
        {
            throw new ArgumentException("$search expression exceeds maximum nesting depth.");
        }

        const int maxDnfClauses = 64;
        return node switch
        {
            SearchTermNode term => [[(term.Term, term.IsNegated, term.IsPhrase)]],
            SearchOrNode or => CombineOr(ExpandSearchDnf(or.Left, remainingDepth - 1), ExpandSearchDnf(or.Right, remainingDepth - 1), maxDnfClauses),
            SearchAndNode and => CombineAnd(ExpandSearchDnf(and.Left, remainingDepth - 1), ExpandSearchDnf(and.Right, remainingDepth - 1), maxDnfClauses),
            _ => []
        };
    }

    private static List<List<(string term, bool isNegated, bool isPhrase)>> CombineOr(
        List<List<(string term, bool isNegated, bool isPhrase)>> left,
        List<List<(string term, bool isNegated, bool isPhrase)>> right,
        int maxClauses)
    {
        if (left.Count + right.Count > maxClauses)
        {
            throw new ArgumentException("$search expression expands to too many clauses.");
        }

        var combined = new List<List<(string term, bool isNegated, bool isPhrase)>>(left.Count + right.Count);
        combined.AddRange(left);
        combined.AddRange(right);
        return combined;
    }

    private static List<List<(string term, bool isNegated, bool isPhrase)>> CombineAnd(
        List<List<(string term, bool isNegated, bool isPhrase)>> left,
        List<List<(string term, bool isNegated, bool isPhrase)>> right,
        int maxClauses)
    {
        if (left.Count * right.Count > maxClauses)
        {
            throw new ArgumentException("$search expression expands to too many clauses.");
        }

        var combined = new List<List<(string term, bool isNegated, bool isPhrase)>>(left.Count * right.Count);
        foreach (var l in left)
        {
            foreach (var r in right)
            {
                var clause = new List<(string term, bool isNegated, bool isPhrase)>(l.Count + r.Count);
                clause.AddRange(l);
                clause.AddRange(r);
                combined.Add(clause);
            }
        }

        return combined;
    }
}
