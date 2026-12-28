#ifndef LOOGA_LIGHTING_TILES_INCLUDED
#define LOOGA_LIGHTING_TILES_INCLUDED

// The screen tiles of the lighting pass (LoogaLightingTiles.compute, LoogaLightingFeature). Keep in sync with LoogaLightingFeature.cs.
#define LOOGA_LIGHTING_TILE_SIZE 16u
// Only sky: a later pass draws it.
#define LOOGA_LIGHTING_TILE_EMPTY 0u
// Only common surfaces and thin leaves without local lights: the short lighting shader (_LOOGA_SIMPLE_LIGHTING) gives the same light.
#define LOOGA_LIGHTING_TILE_SIMPLE 1u
#define LOOGA_LIGHTING_TILE_FULL 2u

#endif
