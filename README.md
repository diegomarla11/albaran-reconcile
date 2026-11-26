# Albarán

Conciliación de pedidos y albaranes para un almacén ficticio. El pedido empieza con **100 unidades pedidas, 60 recibidas y 40 pendientes**. Cada importación muestra qué se aceptó y qué necesita revisión. Proyecto personal de **Diego Martínez Lafuente**.

[![Probar demo](docs/probar-demo.svg)](https://diegomarla11.github.io/albaran-reconcile/)

[![Captura de Albarán con el pedido inicial, 40 unidades pendientes, la recepción de 60 unidades y el panel de importación](docs/demo.png)](https://diegomarla11.github.io/albaran-reconcile/)

## Recorrido de la demo

1. Pulsa **Importar 40 unidades**. El albarán ALB-0186 completa el pedido. El historial muestra las dos recepciones, de 60 y 40 unidades.
2. Pulsa el mismo botón de nuevo. El duplicado enlaza a la recepción original y el total sigue en 100.
3. Pulsa **Reiniciar ejemplo** y luego **Probar exceso de 45**. La discrepancia es de 5 unidades y el total aceptado se mantiene en 60.

También puedes [descargar el CSV](src/Albaran.Demo/wwwroot/samples/recepcion-40.csv) desde el repositorio o la demo y cargarlo con **Cargar archivo CSV**. Cambia la cantidad a 39 después de aceptar el original para comprobar el conflicto. La demo procesa los ficheros con C# en el navegador. Guarda la sesión en memoria y la restaura a su estado inicial al recargar.

## API persistente y pruebas

Requisitos para ejecutar el proyecto: SDK de **.NET 10 LTS**, versión **10.0.404** o posterior dentro de .NET 10. Para el script, instala también PowerShell 7.

Desde la raíz del repositorio, inicia la API:

```sh
dotnet run --project src/Albaran.Api --no-launch-profile -- --urls http://127.0.0.1:5074
```

La API crea `src/Albaran.Api/.data/albaran.db` en el primer arranque y carga el pedido y la recepción inicial. Para ensayar con una base independiente, define `Warehouse__DatabasePath` con una ruta absoluta a un fichero nuevo antes de iniciar la API.

En otra terminal, con una base recién creada:

```sh
pwsh -NoProfile -File scripts/demo-api.ps1
```

La primera petición devuelve `accepted`, la segunda `duplicate`, y el saldo final es **100 pedidas, 100 recibidas, 0 pendientes**. El script hace dos peticiones al mismo fichero con `Content-Type: text/csv` y consulta el saldo por HTTP.

| Método y ruta | Respuesta |
| --- | --- |
| `GET /api/orders/PED-2026-014` | Pedido, cantidades por artículo e historial. |
| `POST /api/receipts/import` | CSV en el cuerpo. `201` aceptado, `200` duplicado, `409` conflicto, `422` línea inválida o exceso. `400` para codificación inválida, `413` para tamaño excesivo y `415` para otro tipo de contenido. |

Ejecuta la compilación y las pruebas con estos comandos:

```sh
dotnet build Albaran.slnx -c Release
dotnet test Albaran.slnx -c Release --no-build
```

Las pruebas de integración lanzan peticiones HTTP y consultan las cantidades y las filas guardadas en archivos SQLite independientes. Incluyen recepciones parciales, cierre exacto, exceso, duplicado, conflicto, reversión ante error de escritura y peticiones simultáneas con albaranes iguales y distintos. El flujo de GitHub Actions ejecuta la compilación y las pruebas, y despliega Blazor en Pages después de que pasen en `main`.

Para abrir la demo en local:

```sh
dotnet run --project src/Albaran.Demo --no-launch-profile -- --urls http://127.0.0.1:5075
```

Abre `http://127.0.0.1:5075/`.

## Dos decisiones técnicas

1. **Una regla de importación para la API y el navegador.** [Albaran.Core](src/Albaran.Core) analiza el CSV y valida todas las líneas antes de aceptar el documento. La identidad es el par proveedor y número de albarán. Se compara una representación normalizada del pedido, los SKU y las cantidades por línea. El orden de las filas, las comillas y los ceros iniciales de la cantidad pueden variar. Cambiar una cantidad crea un conflicto aunque el total coincida si también cambian otras líneas. Los intentos rechazados quedan en el historial y pueden corregirse usando el mismo número.
2. **Una transacción para leer el saldo, decidir y escribir.** [Albaran.Api](src/Albaran.Api) adquiere el bloqueo de escritura de SQLite con `BEGIN IMMEDIATE` antes de consultar el saldo. La segunda petición toma su decisión después de que se confirme la primera. Una restricción `UNIQUE (supplier, number)` protege la identidad en la base y el saldo se calcula con las líneas aceptadas. El historial de cada intento y, cuando procede, las líneas aceptadas se confirman juntos.

## Formato y alcance

El CSV admite UTF-8, hasta 64 KiB, con cabecera `proveedor,albaran,pedido,sku,cantidad`. Cada fila corresponde a una línea física y todas comparten proveedor, albarán y pedido. Las cantidades son enteros positivos. Los identificadores empiezan con una letra ASCII o un dígito y pueden incluir guiones, puntos y guiones bajos.

La API trabaja con un único pedido inicial y presupone uso local. En un almacén real haría falta incorporar la carga de pedidos y asociar cada recepción al pedido correspondiente.
