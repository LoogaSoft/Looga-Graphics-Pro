#ifndef LOOGA_LIGHT_SWARM_INCLUDED
#define LOOGA_LIGHT_SWARM_INCLUDED

// The light of all point lights and spotlights with their shadows, when LightSwarm is on (LoogaLightSwarm.cs). The lighting
// pass then has no loop over these lights. It is a number and not a keyword, so the lighting shader has no new variants.
int _LoogaLightSwarm;
// The diffuse light without the surface color (LoogaLightSwarmDiffuseColor), and the specular light.
TEXTURE2D_X_FLOAT(_LoogaLightSwarmDiffuse);
TEXTURE2D_X_FLOAT(_LoogaLightSwarmSpecular);

// The color that LightSwarm divides out of the diffuse light. Black must not divide by 0.
float3 LoogaLightSwarmDiffuseColor(float3 diffuseColor)
{
    return max(diffuseColor, 0.001);
}

float3 LoadLoogaLightSwarm(uint2 pixel, float3 diffuseColor)
{
    return LOAD_TEXTURE2D_X(_LoogaLightSwarmDiffuse, pixel).rgb * LoogaLightSwarmDiffuseColor(diffuseColor) +
        LOAD_TEXTURE2D_X(_LoogaLightSwarmSpecular, pixel).rgb;
}

#endif
