# Refinamiento de Proveedores, Cotizaciones y Órdenes de Compra
Feature: `insumos-compras-refinamiento`
Branch: `main`

## Specs
- S1: No permitir desactivar un `Proveedor` si tiene al menos un `Insumo` con `Estado == "Activo"` que lo incluya en `ProveedoresIds`; solo permitir desactivar si los insumos asociados están inactivos y/o ningún insumo activo lo tiene asociado.
- S2: En solicitudes de cotización generadas automáticamente en estado `PendienteAprobacion`, permitir editar a nivel grupal (`EditarGrupo`) la cantidad solicitada de los ítems existentes, la fecha/hora preferida de entrega y las notas (sin agregar ni quitar ítems).
- S3: Si no se define fecha y hora preferida en una solicitud de cotización, el correo debe indicar literalmente `"Lo antes posible"`.
- S4: La aprobación de solicitudes de cotización es únicamente grupal (`AprobarGrupo`); al aprobar el grupo, se envía automáticamente el correo (con link público si aplica) a todos los proveedores del grupo.
- S5: En la columna Detalle de la comparativa en `Views/Insumos/Cotizaciones.cshtml`, cuando aún no hay respuesta (`Respuesta == null`), mostrar los insumos y cantidades solicitadas junto a `"Esperando cotización"`.
- S6: En el formulario de respuesta del proveedor (modal interno y link público): si un ítem se marca como no disponible (`Disponible == false`), deshabilitar su campo de precio y selector de tipo de precio; cuando está disponible, el precio mínimo es `1` y el plazo mínimo de entrega es `1` día; si todos los ítems de la solicitud están marcados como no disponibles, deshabilitar también el plazo de entrega dejando solo Notas y Enviar/Registrar.
- S7: No permitir adjudicar una respuesta donde ningún ítem está disponible; si al registrar la última respuesta pendiente de un grupo ninguna respuesta del grupo tiene ítems disponibles, cancelar automáticamente todas las solicitudes del grupo (`Estado = "Cancelada"`); al adjudicar, excluir ítems no disponibles de la `OrdenCompra` y de su correo.
- S8: En el modal de `Views/Insumos/Ordenes.cshtml`, mostrar la unidad de medida junto a las cantidades pedidas y recibidas, agregar la columna `Precio final`, ocultar la carga de recepción hasta que la orden esté `Despachada` e integrar el input de cantidad a recibir directamente en la tabla resumen.

## Tasks
- T1 | S1 | Inline | Commit: done | Bloqueo de desactivación de `Proveedor` asociado a insumos activos en `ProveedorService.CambiarEstadoConAuditoria` + pruebas en `ProveedorCatalogIntegrationTests.cs`.
- T2 | S2, S3, S4, S5 | Inline | Commit: done | Edición grupal `EditarGrupo`, aprobación solo grupal con envío automático de correos, `"Lo antes posible"` en `InsumosEmailFormatter`, detalle de ítems en espera y pruebas.
- T3 | S6, S7 | Inline | Commit: done | Reglas de disponibilidad, precio >= 1, plazo >= 1, deshabilitado dinámico en modal y vista pública, bloqueo de adjudicación, cancelación automática de grupo y filtrado en `OrdenCompra` + pruebas.
- T4 | S8 | Inline | Commit: done | Modal de `Views/Insumos/Ordenes.cshtml` con unidades, columna `Precio final`, recepción oculta hasta `Despachada` e input integrado en tabla resumen + pruebas UI/HTTP.

## Log
- L1: Solicitud de usuario de refinamiento integral sobre desactivación de proveedores, edición/aprobación grupal de cotizaciones, disponibilidad/precios/cancelación automática en respuestas y tabla de recepción en órdenes de compra.
- L2: Verificación completa: 44/44 pruebas UI/consistencia Node.js aprobadas; 110/110 pruebas .NET (0 fallidas, 0 omitidas) aprobadas contra emulador descartable (`Firebase.Tests/run-isolated.ps1` en `127.0.0.1:8190`).
