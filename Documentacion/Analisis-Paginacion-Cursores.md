# PAG-01: viabilidad de cursores en Auditoría, Lavados y Turnos

**Recomendación preliminar:** evaluar navegación relativa siguiente/anterior para consultas por fecha que puedan ejecutar todos sus filtros antes de limitar resultados. Conservar la experiencia numerada y el total donde sean necesarios hasta validar con usuarios el cambio; no hay una decisión humana tomada ni autorización para migrar. La búsqueda, los nombres resueltos y los órdenes alternativos impiden sustituir toda la funcionalidad por un cursor de fecha. Kardex queda fuera de este análisis.

## Consultas actuales y viabilidad

| Módulo / ruta | Filtros y orden efectivos | Paginación y conteo actuales | Viabilidad y obstáculos |
|---|---|---|---|
| Auditoría, listado por `Timestamp` | `registros_auditoria`: rango `Timestamp`, `Action` y `TargetType` por igualdad o `WhereIn` para listas de hasta 10; `Timestamp` y document ID en la misma dirección. | `Offset`/`Limit`; total con `Count()` y fallback a snapshot. | Candidato para cursor cuando la consulta reproduzca exactamente los filtros. Para listas mayores a 10 el constructor omite el filtro; no suponer que el camino físico o su conteo lo aplican después. Validar combinaciones de `in` e índices. |
| Auditoría, otros órdenes | `UserEmail`, `Action`, `TargetType`, `TargetId` y otros órdenes del servicio se resuelven sobre colección en memoria; `TargetName` requiere resolver nombres de otros documentos, con preferencia por `NombreHistorico`. | Orden y recorte en memoria; `TargetName` obtiene registros, resuelve nombres y cuenta antes de paginar. | Cursor por fecha no conserva estos órdenes. Los campos base requieren consultas e índices propios; el nombre resuelto entre colecciones no se ordena directamente con índice de auditoría. |
| Auditoría, búsqueda | Busca texto/fecha en campos base y combina coincidencias por nombre de actor y objeto, resolviendo nombres y quitando duplicados. | Unifica, ordena, cuenta y pagina en memoria. | Subcadenas, unión y nombres cruzados no equivalen a un filtro indexado simple; paginar primero perdería coincidencias y alteraría el total. |
| Lavados | `lavados`: `Estado` con `WhereIn`, `ClienteId` y `VehiculoId` en Firestore; `FechaCreacion`, `Precio`, estado de `Pago` y `EstadoRetiro` en memoria. La búsqueda incluye nombres, patente, empleados, servicios y precio. | Lista y conteo filtran y ordenan en memoria; `Skip`/`Take`. Orden por fecha, cliente, patente, estado, precio, duración, inicio o retiro. | Candidato por `FechaCreacion` solo después de verificar equivalencia de filtros, datos faltantes y búsqueda. Limitar antes de aplicar filtros en memoria produce páginas incompletas y conteos incorrectos; órdenes alternativos requieren diseño independiente. |
| Turnos, listado | `turnos`, orden `InicioUtc` descendente; se proyectan datos relacionados. | Obtiene toda la colección ordenada; no hay conteo en esta consulta. | Candidato a fecha + ID; evaluar lecturas adicionales de proyección por página. Turnos ya existe: la referencia de S4 a un módulo futuro es histórica. |
| Turnos, próximos de cliente | Igualdad `ClienteId` y `Estado` pendiente, rango `InicioUtc` desde ahora, orden ascendente y `Limit(11)`. | Lista acotada; no hay conteo en esta consulta. | Mantener su límite y semántica; si se requiere recorrer más, evaluar cursor `InicioUtc` + ID y el índice existente. No asumir que esta ruta ya necesita paginación. |

Fuentes de implementación: `Services/AuditService.cs` (`ObtenerRegistros`, `BuscarRegistros`, `ConstruirQueryAuditoria`, `ObtenerTotalRegistrosLigero`); `Services/AuditQueryService.cs` (`Buscar`, `ConsultarPorNombre`, `MapearNombresUsuarios`); `Services/LavadoService.cs` (`ObtenerLavadosFiltrados`, `ObtenerTotalLavados`, `AplicarBusqueda`, `AplicarOrdenamiento`); `Services/TurnoConsultaService.cs` (`Listar`, `ProximosDeCliente`); `Views/Lavados/_LavadoTable.cshtml`. Las vistas actuales contemplan páginas numeradas y distintos órdenes: cambiarlos es una modificación funcional, no una mera optimización.

Firestore **sí admite múltiples campos de rango** con restricciones y consideraciones de índice; la suposición histórica de S4 y el comentario en Lavados sobre imposibilidad general de múltiples rangos están desactualizados. Eso no demuestra que cualquier combinación de `WhereIn`, rangos, orden y semántica actual sea válida o eficiente: debe validarse cada consulta concreta.

## Orden, navegación y concurrencia

Para los recorridos por fecha, proponer orden total `(Timestamp, document ID)` en Auditoría, `(FechaCreacion, document ID)` en Lavados y `(InicioUtc, document ID)` en Turnos, con direcciones coherentes y ambos valores en el límite de consulta. Auditoría ya agrega el desempate por `FieldPath.DocumentId` en su consulta temporal. Empates de fecha quedan deterministas para un conjunto sin cambios; verificar presencia y tipo de fecha en datos existentes, además de igualdad de filtros y orden al cambiar de página. Para anterior se necesita invertir consulta/orden y presentar los resultados en el orden esperado; conservar los límites adecuados por navegación. No se define contrato de API ni formato de token.

**Mutaciones: análisis teórico, no observado.** Entre consultas independientes, inserciones antes del límite pueden no aparecer en el recorrido ya iniciado; bajas reducen resultados y actualizaciones de fecha o filtros pueden mover un documento a través del límite, causando omisiones o repetición. El desempate no convierte páginas en una instantánea consistente. Tampoco el offset conserva posiciones ante cambios. No se probaron inserciones, ediciones ni bajas concurrentes aquí; una migración debe ensayar esos casos y acordar tolerancia o una estrategia de instantánea apropiada.

## Índices candidatos, no configuración aprobada

`firestore.indexes.json` declara en `registros_auditoria` `Action` + `Timestamp` descendente y `TargetType` + `Timestamp` descendente; en `turnos`, `ClienteId` + `Estado` + `InicioUtc` ascendente. No declara índices compuestos para la colección **`lavados`**. Un índice declarado no prueba que esté desplegado ni que cubra todas las direcciones o combinaciones.

| Familia a evaluar | Campos reales y candidatos | Validación necesaria |
|---|---|---|
| Auditoría temporal | `Action` y/o `TargetType` más `Timestamp` y desempate por ID; existen los dos índices individuales descritos. | Consultas con ambos filtros, listas, direcciones y conteo; verificar índices efectivamente requeridos y tratamiento de `__name__`, sin duplicar índices automáticos. |
| Lavados temporal | Combinaciones efectivamente usadas de `Estado`, `ClienteId`, `VehiculoId` con `FechaCreacion` y desempate por ID; considerar `Precio` u otros filtros solo si se trasladan a Firestore. | Priorizar familias reales y selectividad; validar rangos múltiples, direcciones, `Pago.Estado`, valores ausentes y semántica de `EstadoRetiro` por defecto antes de proponer índices concretos. No crear el producto cartesiano de filtros. |
| Turnos | Listado por `InicioUtc` + ID; próximos por `ClienteId`, `Estado`, `InicioUtc` + ID. | Comprobar índice simple y el compuesto existente, dirección y desempate para la consulta concreta. |

Los órdenes alternativos necesitan evaluación e índices por familia, no una promesa de cobertura del índice temporal. Los índices adicionales ocupan almacenamiento y aumentan trabajo de escritura; desplegarlos requiere una especificación y aprobación independientes.

## Total numerado frente a recorrido relativo y costos

La UI numerada permite salto directo y muestra total/páginas; exige un conteo coherente con todos los filtros y tiene costo y latencia adicionales. El cursor facilita siguiente/anterior sin saltos arbitrarios ni total obligatorio; volver atrás requiere conservar límites o consultar en sentido inverso. **Se recomienda** navegación relativa para historiales temporales donde se valide que alcanza; mantener total o navegación numerada donde el usuario necesite salto directo, sujeto a decisión posterior. Un `Count()` por sí solo no habilita saltar a una página arbitraria por cursor.

Comparación simbólica, no medición ni precio: para tamaño `P`, página `k` y conjunto filtrado de tamaño `N`, offset recorre aproximadamente `(k−1)P` posiciones además de la página; el cursor parte de un límite y evita ese descarte, pero aún lee resultados y las entradas de índice necesarias, variables por selectividad y consulta. `Count()` recorre entradas de índice coincidentes y añade latencia/lecturas facturables según reglas vigentes; fallback a snapshot trae documentos coincidentes. Listas y conteos en memoria pueden leer hasta el conjunto previo a los filtros locales, más lecturas de nombres relacionados; repetirlos para total y página puede duplicar trabajo. La facturación de lecturas de entradas de índice depende de la forma de consulta y excepciones aplicables: no se asignan tarifas, cifras ni mejoras medidas aquí.

## Fuentes primarias y siguiente paso

- [Múltiples campos de rango](https://firebase.google.com/docs/firestore/query-data/multiple-range-fields)
- [Consultas de agregación](https://firebase.google.com/docs/firestore/query-data/aggregation-queries)
- [Cursores de consulta](https://firebase.google.com/docs/firestore/query-data/query-cursors)

Antes de implementar: validar necesidades de navegación y filtros con usuarios, datos existentes, consultas e índices por familia, costos reales y concurrencia en entorno aislado. Cualquier migración requiere aprobación y especificación independiente; este documento no implementa PAG-01.
