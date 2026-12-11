// Ajustes de imagen del lector: brillo, contraste y gamma, más la nitidez y el modo nocturno.
// Las fórmulas son las de ImageAdjustmentMath (Rendering/ImageAdjustments.cs), que las prueba
// en la CPU. Se compila a ps_2_0 (también funciona con el dibujo por software de WPF) y el código objeto va en
// PageFilterEffect.cs (Bytecode). Para recompilarlo: D3DCompile (d3dcompiler_47.dll, de Windows) con el punto de
// entrada «main», el perfil «ps_2_0» y optimización 3, y pegar el resultado en Base64.

sampler2D input : register(s0);
float4 tone : register(c0);  // x brillo (factor), y contraste (factor), z 1/gamma (exponente), w nitidez (cantidad)
float4 night : register(c1); // x invertir con tono cálido (0/1), y atenuar (0/1)
float4 duv : register(c2);   // lo que mide un píxel en pantalla: ddx(uv).xy y ddy(uv).xy (lo rellena WPF)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 c = tex2D(input, uv);
    float a = max(c.a, 0.0001);
    float3 rgb = c.rgb / a;

    // Nitidez: máscara de enfoque con los cuatro vecinos. Fuera de la imagen (transparente) cuenta el propio píxel,
    // así el borde de cada página no se marca.
    float4 s1 = tex2D(input, uv + duv.xy);
    float4 s2 = tex2D(input, uv - duv.xy);
    float4 s3 = tex2D(input, uv + duv.zw);
    float4 s4 = tex2D(input, uv - duv.zw);
    float3 n = (s1.rgb + s2.rgb + s3.rgb + s4.rgb + (4 - s1.a - s2.a - s3.a - s4.a) * c.rgb) / a;
    rgb = saturate(rgb + tone.w * (4 * rgb - n));

    // Brillo (multiplica, como brightness() de CSS), contraste alrededor del gris medio y gamma.
    rgb = saturate(rgb * tone.x);
    rgb = saturate((rgb - 0.5) * tone.y + 0.5);
    rgb = pow(max(rgb, 0.00001), tone.z);

    // Modo nocturno: invertir con tono cálido o atenuar.
    rgb = lerp(rgb, (1 - rgb) * float3(1.0, 0.9, 0.72), night.x);
    rgb = rgb * lerp(float3(1, 1, 1), float3(0.62, 0.56, 0.45), night.y);

    return float4(rgb * c.a, c.a);
}
