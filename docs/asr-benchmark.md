# Prueba local: Apple SpeechAnalyzer vs Cohere Transcribe 2 Nano

Este experimento responde a una pregunta concreta: ¿conviene ofrecer Nano para **volver a transcribir una clase guardada** en un MacBook Air M5 con 16 GB de memoria unificada? No cambia el motor de EstudIA, no instala ni descarga nada, no forma parte del arranque ni añade una dependencia a la app. Lo ejecutas a mano en el Mac de prueba. No hace falta usar clases reales ni enviarlas a ningún servicio.

## Memoria: qué sabemos y qué no

- El [checkpoint oficial](https://huggingface.co/CohereLabs/cohere-transcribe-2.0-nano/tree/main) ocupa aproximadamente 933 MB en disco. Eso no es RAM.
- Las fichas de las conversiones [BF16](https://huggingface.co/mlx-community/cohere-transcribe-2.0-nano-bf16), [8 bits](https://huggingface.co/mlx-community/cohere-transcribe-2.0-nano-8bit) y [6 bits](https://huggingface.co/mlx-community/cohere-transcribe-2.0-nano-6bit) publican picos de 1,1 GB, 0,7 GB y 0,6 GB respectivamente en su prueba. En [el benchmark de Typd](https://gettypd.app/benchmarks/) la conversión usada allí a 4 bits alcanzó 1,56 GiB de pico. Son entornos y métricas distintos: no extrapolar el extremo inferior a una clase de una hora.
- La cifra comparable de este experimento es el **pico RSS de cada proceso**, en bytes. El pico del asignador MLX cubre los buffers gestionados por MLX, no el proceso entero, y se registra aparte; **no se suma al RSS**. Apple puede ejecutar parte del trabajo en servicios del sistema, por lo que su RSS no representa toda la RAM del Mac. Para decidir, anota además presión de memoria y crecimiento de swap en Monitor de Actividad.

## Cómo probarlo

Prepara una compilación de EstudIA de esta rama. Verifica que los paquetes de idioma de Apple ya están instalados para los idiomas de prueba. Usa un entorno Python local de confianza con MLX y mlx-audio que soporte Cohere Transcribe 2 ([cambio upstream](https://github.com/Neywa-Labs/mlx-audio/pull/1281)), y una carpeta local con los pesos de **Nano**, por ejemplo la conversión BF16 enlazada arriba. Guarda la revisión exacta del modelo y conserva ese mismo directorio en todas las repeticiones. No se admiten IDs remotos para el modelo ni se instala automáticamente ningún activo de idioma de Apple en este modo. Haz la prueba sin conexión si quieres verificar también esta propiedad del entorno.

Crea tres WAV PCM mono de 16 kHz, 16 bits, con su referencia UTF-8 literal y corregida a mano: español técnico, inglés y español con ruido. Puedes grabar frases de prueba propias; evita voces o audio de terceros. Coloca en el mismo directorio un manifiesto con rutas relativas:

```json
[
  {"id":"es-tecnico","audio":"es.wav","reference":"es.txt","language":"es"},
  {"id":"en-tecnico","audio":"en.wav","reference":"en.txt","language":"en"},
  {"id":"es-ruido","audio":"es-ruido.wav","reference":"es-ruido.txt","language":"es"}
]
```

```sh
python3 scripts/benchmark-asr.py \
  --app /ruta/EstudIA.app/Contents/MacOS/StudyAI \
  --mlx-python /ruta/entorno-mlx/bin/python \
  --model-dir /ruta/nano-bf16 \
  --manifest /ruta/muestras/manifest.json \
  --report /ruta/muestras/resultado.json
```

Se ejecutan ambos motores uno detrás del otro, en procesos nuevos; se alterna el orden en cada pasada. El tiempo total incluye arranque y carga. El informe solo contiene métricas, IDs de muestra y metadatos de versiones/hardware, no transcripciones, referencias ni rutas absolutas. Para Apple se usa el camino de ficheros de EstudIA con activos ya instalados, no la captura en vivo. En Nano se solicita transcripción literal y tiempos por palabra. El WER es la distancia de edición en palabras normalizada por la longitud de referencia; se ignoran mayúsculas y puntuación, pero no acentos. Los contadores de tiempos detectan marcas fuera de rango o no monotónicas; no son una medida de precisión temporal y no comparan la granularidad de palabra con la de segmento. Escucha manualmente tres saltos por muestra.

Antes de añadir un botón a la app: repite luego con una grabación pública o propia de 30–60 minutos en el **Air M5 de 16 GB**, con un uso normal del equipo. No lo integres si no mejora las muestras difíciles frente a Apple o si genera presión amarilla sostenida, swap nuevo apreciable o una espera incómoda. No hay un resultado end-to-end en ese Mac todavía.

Prueba sintética del harness (sin modelos; también funciona en Linux): `python3 -B scripts/test-benchmark-asr.py`.
