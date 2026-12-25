// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Protocols.SensorThings.Services;

namespace Honua.Protocols.SensorThings;

internal static partial class SensorThingsEndpoints
{
    internal const int MaxExpandedEntities = 2_000;

    // Rows of page entities that are left for the next page count here and not above.
    internal const int MaxExpansionRows = 2 * MaxExpandedEntities;

    internal const int MaxExpansionQueries = 256;

    // An answer keeps the page entities whose related entities fit, in order, and leaves the others for the
    // next page. When the first page entity alone has too many, its nested collections are cut.
    private sealed class ExpansionBudget
    {
        private int _queriesRemaining = MaxExpansionQueries;
        private int _rowsRemaining = MaxExpansionRows;
        private int[] _usedByPageEntity = [];

        public int KeptPageEntities { get; private set; }

        public void StartPage(int pageEntities, int requiredEntities)
        {
            KeptPageEntities = requiredEntities == 0 ? pageEntities : Math.Min(pageEntities, MaxExpandedEntities / requiredEntities);
            _usedByPageEntity = new int[KeptPageEntities];
            Array.Fill(_usedByPageEntity, requiredEntities);
        }

        public void ChargeQuery()
        {
            if (_queriesRemaining <= 0)
            {
                throw new SensorThingsValidationException("$expand exceeds the maximum number of related queries.");
            }

            _queriesRemaining--;
        }

        public void ChargeRows(int rows) => _rowsRemaining = Math.Max(0, _rowsRemaining - rows);

        public int CollectionCapacity(int entitiesPerMember)
            => Math.Max(0, Math.Min((MaxExpandedEntities - _usedByPageEntity[0]) / entitiesPerMember, _rowsRemaining));

        public int AllotMembers(int[] membersByPageEntity, int entitiesPerMember, int capacity)
        {
            var members = 0;
            var used = 0;
            for (var index = 0; index < KeptPageEntities; index++)
            {
                members += membersByPageEntity[index];
                used += _usedByPageEntity[index] + (membersByPageEntity[index] * entitiesPerMember);
                if (members <= capacity && used <= MaxExpandedEntities)
                {
                    continue;
                }

                members = index == 0 ? capacity : members - membersByPageEntity[index];
                KeptPageEntities = Math.Max(1, index);
                break;
            }

            for (var index = 0; index < KeptPageEntities; index++)
            {
                _usedByPageEntity[index] += Math.Min(membersByPageEntity[index], members) * entitiesPerMember;
            }

            return members;
        }
    }

    // A single related entity is null when it does not exist, so an answer cannot leave it out. Its place
    // is reserved together with the entity that refers to it.
    private static int RequiredRelatedEntities(StaQueryPlan plan)
    {
        var relationships = SensorThingsRelationships.For(plan.Schema.EntitySet);
        return plan.Expansions
            .Where(expansion => !relationships[expansion.Navigation].Many)
            .Sum(static expansion => 1 + RequiredRelatedEntities(NestedPlan(expansion)));
    }

    private static StaQueryPlan NestedPlan(StaExpansion expansion)
        => expansion.NestedPlan ?? throw new SensorThingsValidationException("Invalid nested query.");
}
