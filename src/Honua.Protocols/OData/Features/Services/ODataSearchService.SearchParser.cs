// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataSearchService
{
    internal static List<List<(string term, bool isNegated, bool isPhrase)>> ParseSearchExpression(string search)
    {
        var tokens = SearchTokenRegex().Matches(search).Select(static match => match.Value).ToArray();
        if (tokens.Length == 0)
        {
            return [];
        }

        var parser = new SearchExpressionParser(tokens);
        var expression = parser.ParseOr();
        if (!parser.AtEnd)
        {
            throw new ArgumentException("Invalid $search expression: unexpected closing parenthesis.");
        }

        return ExpandSearchDnf(expression);
    }

    private abstract record SearchNode;
    private sealed record SearchTermNode(string Term, bool IsNegated, bool IsPhrase) : SearchNode;
    private sealed record SearchAndNode(SearchNode Left, SearchNode Right) : SearchNode;
    private sealed record SearchOrNode(SearchNode Left, SearchNode Right) : SearchNode;

    private sealed class SearchExpressionParser(string[] tokens)
    {
        private int _index;
        public bool AtEnd => _index >= tokens.Length;

        public SearchNode ParseOr()
        {
            var left = ParseAnd();
            while (MatchKeyword("OR"))
            {
                left = new SearchOrNode(left, ParseAnd());
            }

            return left;
        }

        private SearchNode ParseAnd()
        {
            var left = ParseUnary();
            while (!AtEnd && !Peek(")") && !PeekKeyword("OR"))
            {
                MatchKeyword("AND");
                left = new SearchAndNode(left, ParseUnary());
            }

            return left;
        }

        private SearchNode ParseUnary()
            => MatchKeyword("NOT")
                ? NegateNode(ParseUnary())
                : ParsePrimary();

        private SearchNode ParsePrimary()
        {
            if (AtEnd)
            {
                throw new ArgumentException("Invalid $search expression: expected search term.");
            }

            var token = tokens[_index++];
            if (token == "(")
            {
                var inner = ParseOr();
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

            return new SearchTermNode(term, false, isPhrase);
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

    private static SearchNode NegateNode(SearchNode node) => node switch
    {
        SearchTermNode term => term with { IsNegated = !term.IsNegated },
        SearchAndNode and => new SearchOrNode(NegateNode(and.Left), NegateNode(and.Right)),
        SearchOrNode or => new SearchAndNode(NegateNode(or.Left), NegateNode(or.Right)),
        _ => throw new ArgumentException("Invalid $search expression.")
    };

    private static List<List<(string term, bool isNegated, bool isPhrase)>> ExpandSearchDnf(SearchNode node)
    {
        const int maxDnfClauses = 64;
        return node switch
        {
            SearchTermNode term => [[(term.Term, term.IsNegated, term.IsPhrase)]],
            SearchOrNode or => CombineOr(ExpandSearchDnf(or.Left), ExpandSearchDnf(or.Right), maxDnfClauses),
            SearchAndNode and => CombineAnd(ExpandSearchDnf(and.Left), ExpandSearchDnf(and.Right), maxDnfClauses),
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
