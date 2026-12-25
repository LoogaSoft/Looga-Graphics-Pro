#ifndef LOOGA_SKY_CUBE_INCLUDED
#define LOOGA_SKY_CUBE_INCLUDED

// Direction of a point on a cube map face. position = place in texels, face = the hardware order (+x, -x, +y, -y, +z, -z).
float3 LoogaCubeDirection(float2 position, uint face, float size)
{
    float2 uv = position / size * 2.0 - 1.0;
    float3 direction;
    switch (face)
    {
        case 0: direction = float3(1.0, -uv.y, -uv.x); break;
        case 1: direction = float3(-1.0, -uv.y, uv.x); break;
        case 2: direction = float3(uv.x, 1.0, uv.y); break;
        case 3: direction = float3(uv.x, -1.0, -uv.y); break;
        case 4: direction = float3(uv.x, -uv.y, 1.0); break;
        default: direction = float3(-uv.x, -uv.y, -1.0); break;
    }
    return normalize(direction);
}

// Direction of the middle of a cube map texel. The sky light capture writes its faces with it, and the sky bodies draw into
// the same faces. id.xy = texel, id.z = face.
float3 LoogaCubeTexelDirection(uint3 id, float size)
{
    return LoogaCubeDirection(float2(id.xy) + 0.5, id.z, size);
}

#endif
