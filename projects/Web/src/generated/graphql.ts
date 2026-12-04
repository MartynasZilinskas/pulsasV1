import type { TypedDocumentNode as DocumentNode } from '@graphql-typed-document-node/core';
/** Internal type. DO NOT USE DIRECTLY. */
type Exact<T extends { [key: string]: unknown }> = { [K in keyof T]: T[K] };
/** Internal type. DO NOT USE DIRECTLY. */
export type Incremental<T> = T | { [P in keyof T]?: P extends ' $fragmentName' | '__typename' ? T[P] : never };
export type AdvertSignatureStatus =
  | 'INVALID_SIGNATURE'
  | 'MALFORMED'
  | 'NOT_CHECKED'
  | 'VERIFIED';

export type MeshNodeRole =
  | 'CLIENT'
  | 'NONE'
  | 'REPEATER'
  | 'RESERVED5'
  | 'RESERVED6'
  | 'RESERVED7'
  | 'RESERVED8'
  | 'RESERVED9'
  | 'RESERVED10'
  | 'RESERVED11'
  | 'RESERVED12'
  | 'RESERVED13'
  | 'RESERVED14'
  | 'RESERVED15'
  | 'ROOM_SERVER'
  | 'SENSOR';

export type MeshPacketPathPrefixWidth =
  | 'ONE_BYTE'
  | 'RESERVED'
  | 'THREE_BYTES'
  | 'TWO_BYTES';

export type MeshPacketReceptionFilterInput = {
  readonly arrivedFrom?: string | null | undefined;
  readonly arrivedTo?: string | null | undefined;
  readonly observerIds?: ReadonlyArray<string | number> | null | undefined;
  readonly packetTypes?: ReadonlyArray<MeshPacketType> | null | undefined;
  readonly regionCodes?: ReadonlyArray<string> | null | undefined;
};

export type MeshPacketReceptionHistogramWindow =
  | 'HISTORICAL'
  | 'ROLLING_DAY'
  | 'ROLLING_MONTH'
  | 'ROLLING_WEEK';

export type MeshPacketSearchInput = {
  readonly term: string;
};

export type MeshPacketType =
  | 'ACK'
  | 'ADVERT'
  | 'ANONYMOUS_REQUEST'
  | 'CONTROL'
  | 'GROUP_DATA'
  | 'GROUP_TEXT'
  | 'MULTIPART'
  | 'PATH'
  | 'RAW_CUSTOM'
  | 'REQUEST'
  | 'RESERVED12'
  | 'RESERVED13'
  | 'RESERVED14'
  | 'RESPONSE'
  | 'TEXT'
  | 'TRACE';

export type PathAssessmentKind =
  | 'DIRECT_REMAINING_ROUTE'
  | 'FLOOD_HISTORY'
  | 'TRACE_PROGRESS';

export type PathAssessmentStatus =
  | 'EMPTY'
  | 'PARTIAL'
  | 'RESOLVED'
  | 'UNRESOLVED'
  | 'UNSUPPORTED_DIRECT_ASSESSMENT'
  | 'UNSUPPORTED_TRACE_ASSESSMENT'
  | 'UNSUPPORTED_VERSION'
  | 'UNSUPPORTED_WIDTH';

export type PathCandidateConfidence =
  | 'STRONG'
  | 'WEAK';

export type PathCandidateReason =
  | 'NEIGHBOUR_SUPPORT'
  | 'PREFIX_MATCH'
  | 'UNIQUE_KNOWN_PREFIX_MATCH';

export type PathHopOutcome =
  | 'AMBIGUOUS'
  | 'RESOLVED'
  | 'UNKNOWN'
  | 'UNRESOLVED';

export type RouteType =
  | 'DIRECT'
  | 'FLOOD'
  | 'TRANSPORT_DIRECT'
  | 'TRANSPORT_FLOOD';

export type RegistryNodeFragment = { readonly id: string, readonly publicKey: string, readonly name: string | null, readonly role: MeshNodeRole | null, readonly sourceType: string, readonly location: { readonly latitude: number, readonly longitude: number } | null };

export type NodeRegistryQueryVariables = Exact<{
  after?: string | null | undefined;
}>;


export type NodeRegistryQuery = { readonly meshNodes: { readonly edges: ReadonlyArray<{ readonly node: { readonly id: string, readonly publicKey: string, readonly name: string | null, readonly role: MeshNodeRole | null, readonly sourceType: string, readonly location: { readonly latitude: number, readonly longitude: number } | null } }>, readonly pageInfo: { readonly hasNextPage: boolean, readonly endCursor: string | null } } };

export type NodeRegistryChangesSubscriptionVariables = Exact<{ [key: string]: never; }>;


export type NodeRegistryChangesSubscription = { readonly meshNodeChanged: { readonly id: string, readonly publicKey: string, readonly name: string | null, readonly role: MeshNodeRole | null, readonly sourceType: string, readonly location: { readonly latitude: number, readonly longitude: number } | null } | null };

export type LiveReceptionFragment = { readonly id: string, readonly arrivedAt: string, readonly observer: { readonly id: string } | null, readonly region: { readonly code: string } | null, readonly packet:
    | { readonly __typename: 'MeshPacket', readonly shortHash: string, readonly displayAlias: string | null, readonly routeType: RouteType, readonly scopeName: string | null, readonly unresolvedScopeCode: string | null, readonly payload:
        | { readonly type: number }
        | { readonly name: string | null, readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly channelHash: string | null, readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
        | { readonly type: number }
       | null }
    | { readonly __typename: 'MeshPacketDecodeError', readonly message: string }
   };

export type LivePacketReceptionsSubscriptionVariables = Exact<{ [key: string]: never; }>;


export type LivePacketReceptionsSubscription = { readonly meshPacketReceptionProcessed: { readonly id: string, readonly arrivedAt: string, readonly observer: { readonly id: string } | null, readonly region: { readonly code: string } | null, readonly packet:
      | { readonly __typename: 'MeshPacket', readonly shortHash: string, readonly displayAlias: string | null, readonly routeType: RouteType, readonly scopeName: string | null, readonly unresolvedScopeCode: string | null, readonly payload:
          | { readonly type: number }
          | { readonly name: string | null, readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly channelHash: string | null, readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
          | { readonly type: number }
         | null }
      | { readonly __typename: 'MeshPacketDecodeError', readonly message: string }
     } | null };

export type InitialMapCenterQueryVariables = Exact<{ [key: string]: never; }>;


export type InitialMapCenterQuery = { readonly initialMapCenter: { readonly latitude: number, readonly longitude: number } | null };

export type MapNodeDetailsQueryVariables = Exact<{
  id: string | number;
}>;


export type MapNodeDetailsQuery = { readonly meshNodeById: { readonly id: string, readonly publicKey: string, readonly name: string | null, readonly role: MeshNodeRole | null, readonly sourceType: string, readonly location: { readonly latitude: number, readonly longitude: number } | null } | null };

export type PacketHistoryQueryVariables = Exact<{
  first?: number | null | undefined;
  after?: string | null | undefined;
  last?: number | null | undefined;
  before?: string | null | undefined;
  aroundReceptionId?: string | number | null | undefined;
  filter: MeshPacketReceptionFilterInput;
  search?: MeshPacketSearchInput | null | undefined;
}>;


export type PacketHistoryQuery = { readonly meshPacketReceptions: { readonly edges: ReadonlyArray<{ readonly node: { readonly id: string, readonly arrivedAt: string, readonly observer: { readonly id: string } | null, readonly region: { readonly code: string } | null, readonly packet:
          | { readonly __typename: 'MeshPacket', readonly shortHash: string, readonly displayAlias: string | null, readonly routeType: RouteType, readonly scopeName: string | null, readonly unresolvedScopeCode: string | null, readonly payload:
              | { readonly type: number }
              | { readonly name: string | null, readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly channelHash: string | null, readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
              | { readonly type: number }
             | null }
          | { readonly __typename: 'MeshPacketDecodeError', readonly message: string }
         } }>, readonly pageInfo: { readonly hasPreviousPage: boolean, readonly startCursor: string | null, readonly hasNextPage: boolean, readonly endCursor: string | null } } };

export type PacketFilterOptionsQueryVariables = Exact<{
  observersAfter?: string | null | undefined;
  regionsAfter?: string | null | undefined;
  readObservers: boolean;
  readRegions: boolean;
}>;


export type PacketFilterOptionsQuery = { readonly observers?: { readonly edges: ReadonlyArray<{ readonly node: { readonly id: string, readonly name: string | null, readonly publicKey: string } }>, readonly pageInfo: { readonly hasNextPage: boolean, readonly endCursor: string | null } }, readonly regions?: { readonly edges: ReadonlyArray<{ readonly node: { readonly code: string } }>, readonly pageInfo: { readonly hasNextPage: boolean, readonly endCursor: string | null } } };

export type PacketReceptionOverviewQueryVariables = Exact<{
  id: string | number;
}>;


export type PacketReceptionOverviewQuery = { readonly meshPacketReceptionById:
    | { readonly __typename: 'MeshPacketReception', readonly heardAt: string | null, readonly rssi: number | null, readonly snr: number | null, readonly id: string, readonly arrivedAt: string, readonly observer: { readonly name: string | null, readonly publicKey: string, readonly id: string } | null, readonly broker: { readonly name: string } | null, readonly packet:
        | { readonly __typename: 'MeshPacket', readonly id: string, readonly pathPrefixWidth: MeshPacketPathPrefixWidth, readonly shortHash: string, readonly displayAlias: string | null, readonly routeType: RouteType, readonly scopeName: string | null, readonly unresolvedScopeCode: string | null, readonly pathHops: ReadonlyArray<{ readonly prefix: string }> | null, readonly payload:
            | { readonly __typename: 'AckPayload', readonly checksumHex: string | null, readonly type: number }
            | { readonly __typename: 'AdvertPayload', readonly name: string | null, readonly role: MeshNodeRole | null, readonly signatureStatus: AdvertSignatureStatus, readonly type: number }
            | { readonly __typename: 'AnonymousRequestPayload', readonly type: number }
            | { readonly __typename: 'ControlPayload', readonly type: number }
            | { readonly __typename: 'GroupDataPayload', readonly type: number }
            | { readonly __typename: 'GroupTextPayload', readonly channelHash: string | null, readonly type: number }
            | { readonly __typename: 'MultipartPayload', readonly type: number }
            | { readonly __typename: 'PathPayload', readonly type: number }
            | { readonly __typename: 'RawCustomPayload', readonly type: number }
            | { readonly __typename: 'RequestPayload', readonly type: number }
            | { readonly __typename: 'Reserved12Payload', readonly type: number }
            | { readonly __typename: 'Reserved13Payload', readonly type: number }
            | { readonly __typename: 'Reserved14Payload', readonly type: number }
            | { readonly __typename: 'ResponsePayload', readonly type: number }
            | { readonly __typename: 'TextPayload', readonly sourceHash: string | null, readonly destinationHash: string | null, readonly type: number }
            | { readonly __typename: 'TracePayload', readonly tag: unknown, readonly flags: number | null, readonly type: number }
           | null }
        | { readonly __typename: 'MeshPacketDecodeError', readonly message: string }
      , readonly pathAssessment: { readonly assessedAt: string, readonly pathKind: PathAssessmentKind, readonly status: PathAssessmentStatus, readonly hops: ReadonlyArray<{ readonly position: number, readonly width: number, readonly prefix: string, readonly outcome: PathHopOutcome, readonly selectedCandidate: { readonly nodeId: string } | null }> } | null, readonly region: { readonly code: string } | null }
    | { readonly __typename: 'MeshPacketReceptionNotFoundError', readonly message: string }
   | null };

export type PacketPathCandidatesQueryVariables = Exact<{
  id: string | number;
  candidateOffset: number;
  candidateCount: number;
}>;


export type PacketPathCandidatesQuery = { readonly meshPacketReceptionById:
    | { readonly __typename: 'MeshPacketReception', readonly pathAssessment: { readonly hops: ReadonlyArray<{ readonly position: number, readonly candidates: { readonly hasMore: boolean, readonly items: ReadonlyArray<{ readonly nodeId: string, readonly publicKey: string, readonly confidence: PathCandidateConfidence, readonly selected: boolean, readonly reasons: ReadonlyArray<PathCandidateReason>, readonly supportCount: number }> } }> } | null }
    | { readonly __typename: 'MeshPacketReceptionNotFoundError', readonly message: string }
   | null };

export type PacketHearingPayloadQueryVariables = Exact<{
  id: string | number;
}>;


export type PacketHearingPayloadQuery = { readonly meshPacketById:
    | { readonly __typename: 'MeshPacket', readonly sharedPayload: { readonly id: string } | null }
    | { readonly __typename: 'MeshPacketNotFoundError', readonly message: string }
   | null };

export type PacketOtherHearingsQueryVariables = Exact<{
  id: string | number;
  after?: string | null | undefined;
}>;


export type PacketOtherHearingsQuery = { readonly meshPacketPayloadById:
    | { readonly __typename: 'MeshPacketPayload', readonly receptions: { readonly edges: ReadonlyArray<{ readonly node: { readonly packetId: string | null, readonly id: string, readonly arrivedAt: string, readonly observer: { readonly name: string | null, readonly publicKey: string, readonly id: string } | null, readonly region: { readonly code: string } | null, readonly packet:
              | { readonly __typename: 'MeshPacket', readonly shortHash: string, readonly displayAlias: string | null, readonly routeType: RouteType, readonly scopeName: string | null, readonly unresolvedScopeCode: string | null, readonly payload:
                  | { readonly type: number }
                  | { readonly name: string | null, readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly channelHash: string | null, readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                  | { readonly type: number }
                 | null }
              | { readonly __typename: 'MeshPacketDecodeError', readonly message: string }
             } }>, readonly pageInfo: { readonly hasNextPage: boolean, readonly endCursor: string | null } } }
    | { readonly __typename: 'MeshPacketPayloadNotFoundError', readonly message: string }
   | null };

export type PacketReceptionHistogramQueryVariables = Exact<{
  window: MeshPacketReceptionHistogramWindow;
  filter: MeshPacketReceptionFilterInput;
  refreshCursor?: string | null | undefined;
}>;


export type PacketReceptionHistogramQuery = { readonly meshPacketReceptionHistogram: { readonly from: string, readonly to: string, readonly sampledAt: string | null, readonly isSnapshot: boolean, readonly nextRefreshCursor: string | null, readonly buckets: ReadonlyArray<{ readonly from: string, readonly to: string, readonly packetTypes: ReadonlyArray<{ readonly packetType: MeshPacketType | null, readonly count: unknown }> }> } };

export const RegistryNodeFragmentDoc = {"kind":"Document","definitions":[{"kind":"FragmentDefinition","name":{"kind":"Name","value":"RegistryNode"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshNode"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}},{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"role"}},{"kind":"Field","name":{"kind":"Name","value":"sourceType"}},{"kind":"Field","name":{"kind":"Name","value":"location"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"latitude"}},{"kind":"Field","name":{"kind":"Name","value":"longitude"}}]}}]}}]} as unknown as DocumentNode<RegistryNodeFragment, unknown>;
export const LiveReceptionFragmentDoc = {"kind":"Document","definitions":[{"kind":"FragmentDefinition","name":{"kind":"Name","value":"LiveReception"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"arrivedAt"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}},{"kind":"Field","name":{"kind":"Name","value":"region"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"shortHash"}},{"kind":"Field","name":{"kind":"Name","value":"displayAlias"}},{"kind":"Field","name":{"kind":"Name","value":"routeType"}},{"kind":"Field","name":{"kind":"Name","value":"scopeName"}},{"kind":"Field","name":{"kind":"Name","value":"unresolvedScopeCode"}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"type"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"GroupTextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"channelHash"}}]}}]}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketDecodeError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}}]}}]}}]} as unknown as DocumentNode<LiveReceptionFragment, unknown>;
export const NodeRegistryDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"NodeRegistry"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"after"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshNodes"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"IntValue","value":"100"}},{"kind":"Argument","name":{"kind":"Name","value":"after"},"value":{"kind":"Variable","name":{"kind":"Name","value":"after"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"edges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"node"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"RegistryNode"}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pageInfo"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasNextPage"}},{"kind":"Field","name":{"kind":"Name","value":"endCursor"}}]}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"RegistryNode"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshNode"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}},{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"role"}},{"kind":"Field","name":{"kind":"Name","value":"sourceType"}},{"kind":"Field","name":{"kind":"Name","value":"location"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"latitude"}},{"kind":"Field","name":{"kind":"Name","value":"longitude"}}]}}]}}]} as unknown as DocumentNode<NodeRegistryQuery, NodeRegistryQueryVariables>;
export const NodeRegistryChangesDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"subscription","name":{"kind":"Name","value":"NodeRegistryChanges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshNodeChanged"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"RegistryNode"}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"RegistryNode"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshNode"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}},{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"role"}},{"kind":"Field","name":{"kind":"Name","value":"sourceType"}},{"kind":"Field","name":{"kind":"Name","value":"location"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"latitude"}},{"kind":"Field","name":{"kind":"Name","value":"longitude"}}]}}]}}]} as unknown as DocumentNode<NodeRegistryChangesSubscription, NodeRegistryChangesSubscriptionVariables>;
export const LivePacketReceptionsDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"subscription","name":{"kind":"Name","value":"LivePacketReceptions"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketReceptionProcessed"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"LiveReception"}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"LiveReception"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"arrivedAt"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}},{"kind":"Field","name":{"kind":"Name","value":"region"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"shortHash"}},{"kind":"Field","name":{"kind":"Name","value":"displayAlias"}},{"kind":"Field","name":{"kind":"Name","value":"routeType"}},{"kind":"Field","name":{"kind":"Name","value":"scopeName"}},{"kind":"Field","name":{"kind":"Name","value":"unresolvedScopeCode"}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"type"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"GroupTextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"channelHash"}}]}}]}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketDecodeError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}}]}}]}}]} as unknown as DocumentNode<LivePacketReceptionsSubscription, LivePacketReceptionsSubscriptionVariables>;
export const InitialMapCenterDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"InitialMapCenter"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"initialMapCenter"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"latitude"}},{"kind":"Field","name":{"kind":"Name","value":"longitude"}}]}}]}}]} as unknown as DocumentNode<InitialMapCenterQuery, InitialMapCenterQueryVariables>;
export const MapNodeDetailsDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"MapNodeDetails"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"id"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshNodeById"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"id"},"value":{"kind":"Variable","name":{"kind":"Name","value":"id"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"RegistryNode"}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"RegistryNode"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshNode"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}},{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"role"}},{"kind":"Field","name":{"kind":"Name","value":"sourceType"}},{"kind":"Field","name":{"kind":"Name","value":"location"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"latitude"}},{"kind":"Field","name":{"kind":"Name","value":"longitude"}}]}}]}}]} as unknown as DocumentNode<MapNodeDetailsQuery, MapNodeDetailsQueryVariables>;
export const PacketHistoryDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketHistory"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"first"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Int"}},"defaultValue":{"kind":"IntValue","value":"32"}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"after"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"last"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Int"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"before"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"aroundReceptionId"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"filter"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReceptionFilterInput"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"search"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketSearchInput"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketReceptions"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"Variable","name":{"kind":"Name","value":"first"}}},{"kind":"Argument","name":{"kind":"Name","value":"after"},"value":{"kind":"Variable","name":{"kind":"Name","value":"after"}}},{"kind":"Argument","name":{"kind":"Name","value":"last"},"value":{"kind":"Variable","name":{"kind":"Name","value":"last"}}},{"kind":"Argument","name":{"kind":"Name","value":"before"},"value":{"kind":"Variable","name":{"kind":"Name","value":"before"}}},{"kind":"Argument","name":{"kind":"Name","value":"aroundReceptionId"},"value":{"kind":"Variable","name":{"kind":"Name","value":"aroundReceptionId"}}},{"kind":"Argument","name":{"kind":"Name","value":"filter"},"value":{"kind":"Variable","name":{"kind":"Name","value":"filter"}}},{"kind":"Argument","name":{"kind":"Name","value":"search"},"value":{"kind":"Variable","name":{"kind":"Name","value":"search"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"edges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"node"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"LiveReception"}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pageInfo"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasPreviousPage"}},{"kind":"Field","name":{"kind":"Name","value":"startCursor"}},{"kind":"Field","name":{"kind":"Name","value":"hasNextPage"}},{"kind":"Field","name":{"kind":"Name","value":"endCursor"}}]}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"LiveReception"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"arrivedAt"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}},{"kind":"Field","name":{"kind":"Name","value":"region"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"shortHash"}},{"kind":"Field","name":{"kind":"Name","value":"displayAlias"}},{"kind":"Field","name":{"kind":"Name","value":"routeType"}},{"kind":"Field","name":{"kind":"Name","value":"scopeName"}},{"kind":"Field","name":{"kind":"Name","value":"unresolvedScopeCode"}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"type"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"GroupTextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"channelHash"}}]}}]}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketDecodeError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}}]}}]}}]} as unknown as DocumentNode<PacketHistoryQuery, PacketHistoryQueryVariables>;
export const PacketFilterOptionsDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketFilterOptions"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"observersAfter"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"regionsAfter"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"readObservers"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"Boolean"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"readRegions"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"Boolean"}}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"observers"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"IntValue","value":"100"}},{"kind":"Argument","name":{"kind":"Name","value":"after"},"value":{"kind":"Variable","name":{"kind":"Name","value":"observersAfter"}}}],"directives":[{"kind":"Directive","name":{"kind":"Name","value":"include"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"if"},"value":{"kind":"Variable","name":{"kind":"Name","value":"readObservers"}}}]}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"edges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"node"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pageInfo"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasNextPage"}},{"kind":"Field","name":{"kind":"Name","value":"endCursor"}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"regions"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"IntValue","value":"100"}},{"kind":"Argument","name":{"kind":"Name","value":"after"},"value":{"kind":"Variable","name":{"kind":"Name","value":"regionsAfter"}}}],"directives":[{"kind":"Directive","name":{"kind":"Name","value":"include"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"if"},"value":{"kind":"Variable","name":{"kind":"Name","value":"readRegions"}}}]}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"edges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"node"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pageInfo"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasNextPage"}},{"kind":"Field","name":{"kind":"Name","value":"endCursor"}}]}}]}}]}}]} as unknown as DocumentNode<PacketFilterOptionsQuery, PacketFilterOptionsQueryVariables>;
export const PacketReceptionOverviewDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketReceptionOverview"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"id"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketReceptionById"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"id"},"value":{"kind":"Variable","name":{"kind":"Name","value":"id"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReceptionNotFoundError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"LiveReception"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}}]}},{"kind":"Field","name":{"kind":"Name","value":"broker"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"Field","name":{"kind":"Name","value":"heardAt"}},{"kind":"Field","name":{"kind":"Name","value":"rssi"}},{"kind":"Field","name":{"kind":"Name","value":"snr"}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"pathPrefixWidth"}},{"kind":"Field","name":{"kind":"Name","value":"pathHops"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"prefix"}}]}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"role"}},{"kind":"Field","name":{"kind":"Name","value":"signatureStatus"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"TextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"sourceHash"}},{"kind":"Field","name":{"kind":"Name","value":"destinationHash"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AckPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"checksumHex"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"TracePayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"tag"}},{"kind":"Field","name":{"kind":"Name","value":"flags"}}]}}]}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pathAssessment"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"assessedAt"}},{"kind":"Field","name":{"kind":"Name","value":"pathKind"}},{"kind":"Field","name":{"kind":"Name","value":"status"}},{"kind":"Field","name":{"kind":"Name","value":"hops"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"position"}},{"kind":"Field","name":{"kind":"Name","value":"width"}},{"kind":"Field","name":{"kind":"Name","value":"prefix"}},{"kind":"Field","name":{"kind":"Name","value":"outcome"}},{"kind":"Field","name":{"kind":"Name","value":"selectedCandidate"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"nodeId"}}]}}]}}]}}]}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"LiveReception"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"arrivedAt"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}},{"kind":"Field","name":{"kind":"Name","value":"region"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"shortHash"}},{"kind":"Field","name":{"kind":"Name","value":"displayAlias"}},{"kind":"Field","name":{"kind":"Name","value":"routeType"}},{"kind":"Field","name":{"kind":"Name","value":"scopeName"}},{"kind":"Field","name":{"kind":"Name","value":"unresolvedScopeCode"}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"type"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"GroupTextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"channelHash"}}]}}]}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketDecodeError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}}]}}]}}]} as unknown as DocumentNode<PacketReceptionOverviewQuery, PacketReceptionOverviewQueryVariables>;
export const PacketPathCandidatesDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketPathCandidates"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"id"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"candidateOffset"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"Int"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"candidateCount"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"Int"}}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketReceptionById"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"id"},"value":{"kind":"Variable","name":{"kind":"Name","value":"id"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReceptionNotFoundError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"pathAssessment"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hops"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"position"}},{"kind":"Field","name":{"kind":"Name","value":"candidates"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"Variable","name":{"kind":"Name","value":"candidateCount"}}},{"kind":"Argument","name":{"kind":"Name","value":"offset"},"value":{"kind":"Variable","name":{"kind":"Name","value":"candidateOffset"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasMore"}},{"kind":"Field","name":{"kind":"Name","value":"items"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"nodeId"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}},{"kind":"Field","name":{"kind":"Name","value":"confidence"}},{"kind":"Field","name":{"kind":"Name","value":"selected"}},{"kind":"Field","name":{"kind":"Name","value":"reasons"}},{"kind":"Field","name":{"kind":"Name","value":"supportCount"}}]}}]}}]}}]}}]}}]}}]}}]} as unknown as DocumentNode<PacketPathCandidatesQuery, PacketPathCandidatesQueryVariables>;
export const PacketHearingPayloadDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketHearingPayload"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"id"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketById"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"id"},"value":{"kind":"Variable","name":{"kind":"Name","value":"id"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketNotFoundError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"sharedPayload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}}]}}]}}]}}]} as unknown as DocumentNode<PacketHearingPayloadQuery, PacketHearingPayloadQueryVariables>;
export const PacketOtherHearingsDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketOtherHearings"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"id"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"ID"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"after"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketPayloadById"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"id"},"value":{"kind":"Variable","name":{"kind":"Name","value":"id"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketPayloadNotFoundError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"receptions"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"first"},"value":{"kind":"IntValue","value":"32"}},{"kind":"Argument","name":{"kind":"Name","value":"after"},"value":{"kind":"Variable","name":{"kind":"Name","value":"after"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"edges"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"node"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"FragmentSpread","name":{"kind":"Name","value":"LiveReception"}},{"kind":"Field","name":{"kind":"Name","value":"packetId"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}},{"kind":"Field","name":{"kind":"Name","value":"publicKey"}}]}}]}}]}},{"kind":"Field","name":{"kind":"Name","value":"pageInfo"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"hasNextPage"}},{"kind":"Field","name":{"kind":"Name","value":"endCursor"}}]}}]}}]}}]}}]}},{"kind":"FragmentDefinition","name":{"kind":"Name","value":"LiveReception"},"typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReception"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}},{"kind":"Field","name":{"kind":"Name","value":"arrivedAt"}},{"kind":"Field","name":{"kind":"Name","value":"observer"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"id"}}]}},{"kind":"Field","name":{"kind":"Name","value":"region"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"code"}}]}},{"kind":"Field","name":{"kind":"Name","value":"packet"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"__typename"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacket"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"shortHash"}},{"kind":"Field","name":{"kind":"Name","value":"displayAlias"}},{"kind":"Field","name":{"kind":"Name","value":"routeType"}},{"kind":"Field","name":{"kind":"Name","value":"scopeName"}},{"kind":"Field","name":{"kind":"Name","value":"unresolvedScopeCode"}},{"kind":"Field","name":{"kind":"Name","value":"payload"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"type"}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"AdvertPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"name"}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"GroupTextPayload"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"channelHash"}}]}}]}}]}},{"kind":"InlineFragment","typeCondition":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketDecodeError"}},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"message"}}]}}]}}]}}]} as unknown as DocumentNode<PacketOtherHearingsQuery, PacketOtherHearingsQueryVariables>;
export const PacketReceptionHistogramDocument = {"kind":"Document","definitions":[{"kind":"OperationDefinition","operation":"query","name":{"kind":"Name","value":"PacketReceptionHistogram"},"variableDefinitions":[{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"window"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReceptionHistogramWindow"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"filter"}},"type":{"kind":"NonNullType","type":{"kind":"NamedType","name":{"kind":"Name","value":"MeshPacketReceptionFilterInput"}}}},{"kind":"VariableDefinition","variable":{"kind":"Variable","name":{"kind":"Name","value":"refreshCursor"}},"type":{"kind":"NamedType","name":{"kind":"Name","value":"Cursor"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"meshPacketReceptionHistogram"},"arguments":[{"kind":"Argument","name":{"kind":"Name","value":"window"},"value":{"kind":"Variable","name":{"kind":"Name","value":"window"}}},{"kind":"Argument","name":{"kind":"Name","value":"filter"},"value":{"kind":"Variable","name":{"kind":"Name","value":"filter"}}},{"kind":"Argument","name":{"kind":"Name","value":"refreshCursor"},"value":{"kind":"Variable","name":{"kind":"Name","value":"refreshCursor"}}}],"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"from"}},{"kind":"Field","name":{"kind":"Name","value":"to"}},{"kind":"Field","name":{"kind":"Name","value":"sampledAt"}},{"kind":"Field","name":{"kind":"Name","value":"isSnapshot"}},{"kind":"Field","name":{"kind":"Name","value":"nextRefreshCursor"}},{"kind":"Field","name":{"kind":"Name","value":"buckets"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"from"}},{"kind":"Field","name":{"kind":"Name","value":"to"}},{"kind":"Field","name":{"kind":"Name","value":"packetTypes"},"selectionSet":{"kind":"SelectionSet","selections":[{"kind":"Field","name":{"kind":"Name","value":"packetType"}},{"kind":"Field","name":{"kind":"Name","value":"count"}}]}}]}}]}}]}}]} as unknown as DocumentNode<PacketReceptionHistogramQuery, PacketReceptionHistogramQueryVariables>;