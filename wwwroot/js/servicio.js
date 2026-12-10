/**
 * ================================================
 * SERVICIO.JS - FUNCIONALIDAD DE LA PÁGINA DE SERVICIOS
 * ================================================
 */

(function () {
    'use strict';
    let tableSequence = 0;

    let servicioMsgTimeout = null;
    let tableMsgTimeout = null;
    let searchTimeout = null;
    let currentSearchTerm = '';

    function appendFormDataToParams(params, form) {
        if (window.SiteModule?.appendFormDataToParams) {
            return window.SiteModule.appendFormDataToParams(params, form);
        }
        for (const [key, value] of new FormData(form).entries()) params.append(key, value);
        return params;
    }

    // =====================================
    // INICIALIZACIÓN DEL MÓDULO
    // =====================================
    window.PageModules = window.PageModules || {};
    window.PageModules.servicios = {
        init: initializeServiciosPage
    };

    /**
     * Inicializa la funcionalidad específica de la página de Servicios
     */
    function initializeServiciosPage() {
        setupFormValidation();
        setupModals();
        setupAccordion();
        setupDescriptionAutoGrow();
        setupFormMessageHandler();
        setupSearchWithDebounce();
        setupFilterFormSubmit(); // nuevo: manejar submit de filtros
        setupFormatoPatenteValidation(); // Validación de formato de patente
        initFilterTooltips(); // ✅ NUEVO: Inicializar validación de filtros
        window.CommonUtils?.setupDefaultFilterForm();
        protegerTipoVehiculoEnEdicion();
        protegerTipoServicioEnEdicion();
        renderServicioRecipeList();
        actualizarVisibilidadReceta();
    }

    // IMPORTANTE: asegurar que init se ejecute siempre
    // Evita que los formularios hagan submit tradicional (recarga),
    // engancha eventos de los modales (abrir/cerrar) y AJAX de crear/eliminar tipos.
    document.addEventListener('DOMContentLoaded', () => {
        try {
            window.PageModules?.servicios?.init();
        } catch (e) {
            // fallback por si se renombra el módulo
            initializeServiciosPage();
        }
        window.initPrecioProgramadoForm?.();
    });

    // =====================================
    // CONFIGURACIÓN INICIAL
    // =====================================
    /**
     * Verifica si estamos editando para abrir el acordeón
     */
    function checkEditMode() {
        const formTitle = document.getElementById('form-title');
        if (formTitle && formTitle.textContent.includes('Editando')) {
            const accordion = document.getElementById('accordion-flush-body-1');
            if (accordion) accordion.classList.remove('hidden');
        }
    }

    /**
     * Configura autoGrow para el campo descripción
     */
    function setupDescriptionAutoGrow() {
        const descripcionField = document.getElementById('Descripcion');
        if (descripcionField) {
            window.SiteModule?.autoGrow(descripcionField);
        }
    }

    /**
     * Configura el manejo de mensajes del formulario
     */
    function setupFormMessageHandler() {
        document.addEventListener('input', (e) => {
            if (e.target.closest('#servicio-form')) {
                hideServicioMessage();
            }
        });
    }

    // =====================================
    // ACORDEONES
    // =====================================
    /**
     * Configura el comportamiento de acordeones
     */
    function setupAccordion() {
        const hayErrores = document.getElementById('error-alert') ||
            document.getElementById('success-alert');
        const servicioFormErrors = document.getElementById('servicio-form')?.querySelector('.validation-message');
        const formularioEdicion = document.getElementById('form-title')?.textContent.includes('Editando');

        if (hayErrores || servicioFormErrors || formularioEdicion) {
            openAccordion();
        }
    }

    /**
     * Abre el acordeón del formulario
     */
    function openAccordion() {
        const accordion = document.getElementById('accordion-flush-body-1');
        if (accordion && accordion.classList.contains('hidden')) {
            accordion.classList.remove('hidden');

            const accordionButton = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
            if (accordionButton) {
                accordionButton.setAttribute('aria-expanded', 'true');
                const icon = accordionButton.querySelector('[data-accordion-icon]');
                if (icon) icon.classList.add('rotate-180');
            }
        }
    }

    // =====================================
    // BUSQUEDA DE LA TABLA
    // =====================================
    /**
    * Configura la búsqueda con debouncing
    */
    function setupSearchWithDebounce() {
        const searchInput = document.getElementById('simple-search');
        if (!searchInput) return;

        // Remover event listeners anteriores
        const newSearchInput = searchInput.cloneNode(true);
        searchInput.parentNode.replaceChild(newSearchInput, searchInput);

        // Inicializar estado con el valor actual del input (si vino del servidor)
        currentSearchTerm = newSearchInput.value?.trim() || '';

        newSearchInput.addEventListener('input', function () {
            const searchTerm = this.value.trim();

            if (searchTimeout) clearTimeout(searchTimeout);

            // Debouncing
            searchTimeout = setTimeout(() => {
                if (searchTerm === '') {
                    currentSearchTerm = '';
                    reloadServicioTable(1, { silent: true });
                    return;
                }
                performServerSearch(searchTerm, { silent: true });
            }, 500);
        });
    }

    /**
     * Realiza búsqueda en el servidor
     */
    function performServerSearch(searchTerm = '', filterOptions = { silent: true }) {
        currentSearchTerm = searchTerm;
        return reloadServicioTable(1, filterOptions);
    }

    // =====================================
    // ORDENAMIENTO DE TABLA
    // =====================================
    /**
     * Maneja el ordenamiento de la tabla
     * @param {string} sortBy - Campo por el cual ordenar
     */
    function sortTable(sortBy) {
        // Obtener valores actuales
        const currentSortBy = document.getElementById('current-sort-by')?.value || 'Nombre';
        const currentSortOrder = document.getElementById('current-sort-order')?.value || 'asc';

        let newSortOrder = 'asc';

        // Si es la misma columna, cambiar dirección
        if (currentSortBy === sortBy) {
            newSortOrder = currentSortOrder === 'asc' ? 'desc' : 'asc';
        }

        // Actualizar inputs ocultos
        const sortByInput = document.getElementById('current-sort-by');
        const sortOrderInput = document.getElementById('current-sort-order');

        if (sortByInput) sortByInput.value = sortBy;
        if (sortOrderInput) sortOrderInput.value = newSortOrder;

        // Recargar tabla
        reloadServicioTable(1);
    }

    /**
     * Obtiene los parámetros de ordenamiento actuales
     */
    function getCurrentSort() {
        return window.SiteModule?.getSortState?.('Nombre', 'asc') || {
            sortBy: document.getElementById('current-sort-by')?.value || 'Nombre',
            sortOrder: document.getElementById('current-sort-order')?.value || 'asc'
        };
    }

    // =====================================
    // RECARGA DE TABLA CON ORDENAMIENTO
    // =====================================
    /**
     * Recarga la tabla de servicios con filtros y ordenamiento actuales
     * @param {number} page - Número de página
     */
    function reloadServicioTable(page, filterOptions = { silent: true }) {
        if (!document.getElementById('servicio-table-container')) return;
        // Obtener filtros actuales del formulario
        const filterForm = document.getElementById('filterForm');
        const params = new URLSearchParams();

        if (filterForm) {
            appendFormDataToParams(params, filterForm);
        }

        // Orden actual
        const currentSort = getCurrentSort();
        params.set('pageNumber', page.toString());
        params.set('sortBy', currentSort.sortBy);
        params.set('sortOrder', currentSort.sortOrder);

        // Si hay búsqueda activa, mantener paginación y ordenamiento dentro del contexto de búsqueda
        let url;
        if (currentSearchTerm && currentSearchTerm.trim().length > 0) {
            params.set('searchTerm', currentSearchTerm.trim());
            url = `/Servicio/SearchPartial?${params.toString()}`;
        } else {
            url = `/Servicio/TablePartial?${params.toString()}`;
        }

        const sequence = ++tableSequence;
        return window.Peticiones.filtrar('servicio', () => window.Peticiones.enviar(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(r => { if (!r.ok) throw new Error(`HTTP ${r.status}`); return r.text(); })
            .then(html => {
                if (sequence !== tableSequence) throw new DOMException('Obsolete', 'AbortError');
                const cont = document.getElementById('servicio-table-container');
                cont.innerHTML = html;
                const cp = document.getElementById('current-page-value')?.value;
                if (cp) cont.dataset.currentPage = cp;
                // REINICIALIZAR FILTROS TRAS REEMPLAZO DINÁMICO
                window.CommonUtils?.setupDefaultFilterForm?.();
                // Si usas Flowbite para dropdown/modals dinámicos:
                if (typeof initModals === 'function') { initModals(); }
                if (typeof initDropdowns === 'function') { initDropdowns(); }
            })
        , filterOptions);
    }

    /**
     * Obtiene la página current de la tabla
     */
    function getCurrentTablePage() {
        return parseInt(document.getElementById('servicio-table-container')?.dataset.currentPage || '1');
    }

    // =====================================
    // VALIDACIÓN DE FORMULARIOS
    // =====================================
    /**
     * Configura la validación del formulario de servicios
     */
    function setupFormValidation() {
        const servicioForm = document.getElementById('servicio-form');
        if (!servicioForm) return;

        setupFieldValidation();
        actualizarVisibilidadReceta();
        if (!servicioForm.hasAttribute('data-recipe-reset-setup')) {
            const etapasIniciales = document.getElementById('etapas-json')?.value || '[]';
            const recetaInicial = document.getElementById('RecetaJson')?.value || '[]';
            servicioForm.addEventListener('reset', () => setTimeout(() => {
                const etapas = document.getElementById('etapas-json');
                const receta = document.getElementById('RecetaJson');
                if (etapas) etapas.value = etapasIniciales;
                if (receta) receta.value = recetaInicial;
                actualizarVisibilidadReceta();
                renderServicioRecipeList();
                const count = document.getElementById('etapas-count');
                if (count) { try { count.textContent = JSON.parse(document.getElementById('etapas-json')?.value || '[]').length; } catch { count.textContent = '0'; } }
            }, 0));
            servicioForm.setAttribute('data-recipe-reset-setup', 'true');
        }

        if (!servicioForm.hasAttribute('data-validation-setup')) {
            servicioForm.addEventListener('submit', validateFormOnSubmit);
            servicioForm.setAttribute('data-validation-setup', 'true');
        }
    }

    /**
     * Configura validación de campos individuales
     */
    function setupFieldValidation() {
        setupNombreValidation();
        setupPrecioValidation();
        setupTiempoEstimadoValidation();
        setupEtapaNombreValidation();
    }

    /**
     * Configura validación del campo Nombre
     */
    function setupNombreValidation() {
        const input = document.getElementById('nuevaEtapaNombre');
        if (!input || input.hasAttribute('data-validation-setup')) return;

        const allowedRegex = /^[a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]*$/;
        const stripRegex = /[^a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]/g;
        const minLength = 3;

        // Filtra mientras se escribe
        input.addEventListener('input', function () {
            if (!allowedRegex.test(this.value)) {
                this.classList.add('border-red-500');
                this.value = this.value.replace(stripRegex, '');
            } else {
                this.classList.remove('border-red-500');
            }

            // ✅ NUEVO: Validar longitud mínima
            if (this.value.trim().length > 0 && this.value.trim().length < minLength) {
                this.setCustomValidity(`El nombre debe tener al menos ${minLength} letras`);
                this.classList.add('border-red-500');
            } else {
                this.setCustomValidity('');
                if (allowedRegex.test(this.value)) {
                    this.classList.remove('border-red-500');
                }
            }
        });

        // Normaliza lo pegado
        input.addEventListener('paste', (e) => {
            setTimeout(() => {
                if (!allowedRegex.test(input.value)) {
                    input.classList.add('border-red-500');
                    input.value = input.value.replace(stripRegex, '');
                } else {
                    input.classList.remove('border-red-500');
                }

                // Validar longitud después del paste
                if (input.value.trim().length > 0 && input.value.trim().length < minLength) {
                    input.setCustomValidity(`El nombre debe tener al menos ${minLength} letras`);
                    input.classList.add('border-red-500');
                } else {
                    input.setCustomValidity('');
                }
            }, 0);
        });

        // Validar en blur
        input.addEventListener('blur', function () {
            if (this.value.trim().length > 0 && this.value.trim().length < minLength) {
                this.setCustomValidity(`El nombre debe tener al menos ${minLength} letras`);
                this.classList.add('border-red-500');
            }
        });

        input.setAttribute('data-validation-setup', 'true');
    }

    /**
     * Configura validación del campo Precio
     */
    function setupPrecioValidation() {
        const precioInput = document.getElementById('Precio');
        if (!precioInput) return;

        precioInput.addEventListener('input', function () {
            const value = parseFloat(this.value);
            if (isNaN(value) || value < 0) {
                this.classList.add('border-red-500');
                if (value < 0) {
                    this.value = Math.abs(value);
                }
            } else {
                this.classList.remove('border-red-500');
            }
        });

        precioInput.addEventListener('blur', function () {
            const value = parseFloat(this.value);
            if (isNaN(value) || value < 0) {
                this.value = '0';
                this.classList.remove('border-red-500');
            }
        });
    }

    /**
     * Configura validación del campo Tiempo Estimado
     */
    function setupTiempoEstimadoValidation() {
        const tiempoEstimadoInput = document.getElementById('TiempoEstimado');
        if (!tiempoEstimadoInput) return;

        tiempoEstimadoInput.addEventListener('input', function () {
            const value = parseInt(this.value);
            if (isNaN(value) || value <= 0) {
                this.classList.add('border-red-500');
                if (value <= 0) {
                    this.value = 1;
                    this.classList.remove('border-red-500');
                }
            } else {
                this.classList.remove('border-red-500');
            }
        });

        tiempoEstimadoInput.addEventListener('blur', function () {
            const value = parseInt(this.value);
            if (isNaN(value) || value <= 0) {
                this.value = '1';
                this.classList.remove('border-red-500');
            }
        });
    }

    // Coloca esta función cerca de las demás funciones de validación
    function setupEtapaNombreValidation() {
        const input = document.getElementById('nuevaEtapaNombre');
        if (!input || input.hasAttribute('data-validation-setup')) return;

        const allowedRegex = /^[a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]*$/;
        const stripRegex = /[^a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]/g;

        // Filtra mientras se escribe
        input.addEventListener('input', function () {
            if (!allowedRegex.test(this.value)) {
                this.classList.add('border-red-500');
                this.value = this.value.replace(stripRegex, '');
            } else {
                this.classList.remove('border-red-500');
            }
        });

        // Normaliza lo pegado
        input.addEventListener('paste', (e) => {
            // Esperar a que el pegado termine
            setTimeout(() => {
                if (!allowedRegex.test(input.value)) {
                    input.classList.add('border-red-500');
                    input.value = input.value.replace(stripRegex, '');
                } else {
                    input.classList.remove('border-red-500');
                }
            }, 0);
        });

        input.setAttribute('data-validation-setup', 'true');
    }

    /**
     * Valida el formulario al enviarlo
     */
    function validateFormOnSubmit(e) {
        const servicioForm = this;
        const requiredFields = servicioForm.querySelectorAll('[required]');
        let allValid = true;

        // Verificar campos requeridos
        requiredFields.forEach(field => {
            if (!field.value.trim()) {
                allValid = false;
                field.classList.add('border-red-500');
            } else {
                field.classList.remove('border-red-500');
            }
        });

        if (!allValid) {
            e.preventDefault();
            showFormError("Por favor, complete todos los campos obligatorios.");
            return;
        }

        // Validaciones específicas
        const validationErrors = performSpecificValidations();
        if (validationErrors.length > 0) {
            e.preventDefault();
            showFormError(validationErrors.join('<br>'));
        }
    }

    /**
     * Realiza validaciones específicas de los campos
     */
    function performSpecificValidations() {
        const errors = [];
        const nombreInput = document.getElementById('Nombre');
        const precioInput = document.getElementById('Precio');
        const tiempoEstimadoInput = document.getElementById('TiempoEstimado');

        // Validar nombre
        const nombreValue = nombreInput?.value.trim();
        const nombreRegex = /^[a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]+$/;
        if (nombreValue && (!nombreRegex.test(nombreValue) || nombreValue === '')) {
            nombreInput.classList.add('border-red-500');
            errors.push("El nombre solo puede contener letras y espacios");
        } else if (nombreInput) {
            nombreInput.classList.remove('border-red-500');
        }

        // Validar precio
        const precioValue = parseFloat(precioInput?.value);
        if (precioInput && (isNaN(precioValue) || precioValue < 0)) {
            precioInput.classList.add('border-red-500');
            errors.push("El precio debe ser igual o mayor a 0");
        } else if (precioInput) {
            precioInput.classList.remove('border-red-500');
        }

        // Validar tiempo estimado
        const tiempoEstimadoValue = parseInt(tiempoEstimadoInput?.value);
        if (tiempoEstimadoInput && (isNaN(tiempoEstimadoValue) || tiempoEstimadoValue <= 0)) {
            tiempoEstimadoInput.classList.add('border-red-500');
            errors.push("El tiempo estimado debe ser mayor a 0");
        } else if (tiempoEstimadoInput) {
            tiempoEstimadoInput.classList.remove('border-red-500');
        }

        return errors;
    }

    /**
     * Muestra error en el formulario
     */
    function showFormError(message) {
        openAccordion();

        let errorDiv = document.getElementById('form-error-message');
        if (!errorDiv) {
            const servicioForm = document.getElementById('servicio-form');
            errorDiv = document.createElement('div');
            errorDiv.id = 'form-error-message';
            errorDiv.className = 'p-4 mb-4 text-sm text-red-800 rounded-lg bg-red-50 dark:bg-gray-800 dark:text-red-400';
            servicioForm.appendChild(errorDiv);
        }

        errorDiv.innerHTML = '<span class="font-medium">¡Error!</span> ' + message;
    }

    // =====================================
    // GESTIÓN DE MODALES
    // =====================================
    /**
     * Configura todos los modales de la página
     */
    function setupModals() {
        setupServiceTypeModals();
        setupVehicleTypeModals();

        // Inicializar Flowbite modals para compatibilidad cross-browser
        if (typeof initModals === 'function') {
            initModals();
        }

        // Asegurar cierre robusto en X y Cancelar
        addModalCloseHandlers('defaultModal');
        addModalCloseHandlers('eliminarTipoModal');
        addModalCloseHandlers('tipoVehiculoModal');
        addModalCloseHandlers('eliminarTipoVehiculoModal');
        addModalCloseHandlers('etapasModal');
        addModalCloseHandlers('servicioConfirmModal');
    }

    function addModalCloseHandlers(modalId) {
        const closeBtns = document.querySelectorAll(`[data-modal-hide="${modalId}"]`);
        closeBtns.forEach(btn => {
            if (btn.hasAttribute('data-close-setup')) return;
            btn.addEventListener('click', (e) => {
                // Asegura cierre incluso si Flowbite no reacciona
                e.preventDefault();
                e.stopPropagation();
                e.stopImmediatePropagation();
                cerrarModal(modalId);
            });
            btn.setAttribute('data-close-setup', 'true');
        });
    }

    /**
     * Configura modales de tipos de servicio
     */
    function setupServiceTypeModals() {
        // Configurar formulario de crear tipo de servicio
        const formCrearTipo = document.getElementById('formCrearTipoServicio');
        if (formCrearTipo && !formCrearTipo.hasAttribute('data-setup')) {
            formCrearTipo.addEventListener('submit', async function (e) {
                e.preventDefault();
                e.stopPropagation();
                await handleCrearTipoServicio(this);
            });
            formCrearTipo.setAttribute('data-setup', 'true');
        }

        // Configurar formulario de eliminar tipo de servicio
        const formEliminarTipo = document.getElementById('formEliminarTipo');
        if (formEliminarTipo && !formEliminarTipo.hasAttribute('data-setup')) {
            formEliminarTipo.addEventListener('submit', async function (e) {
                e.preventDefault();
                e.stopPropagation();
                await handleEliminarTipoServicio(this);
            });
            formEliminarTipo.setAttribute('data-setup', 'true');
        }

        // Configurar botones que abren modal de eliminar (para llenar el input hidden)
        const btnsEliminarTipo = document.querySelectorAll('[data-modal-toggle="eliminarTipoModal"]');
        btnsEliminarTipo.forEach(btn => {
            btn.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();

                const tipoSeleccionado = document.getElementById('Tipo')?.value;
                const eliminInput = document.getElementById('nombreTipoEliminar');
                if (eliminInput) eliminInput.value = tipoSeleccionado;

                abrirModal('eliminarTipoModal');
            });
        });

        // Configurar botones de abrir modal de crear
        const btnsCrearTipo = document.querySelectorAll('[data-modal-toggle="defaultModal"]');
        btnsCrearTipo.forEach(btn => {
            btn.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();

                abrirModal('defaultModal');
            });
        });
    }

    /**
     * Configura modales de tipos de vehículo
     */
    function setupVehicleTypeModals() {
        // Configurar formulario de crear tipo de vehículo
        const formCrearTipoVehiculo = document.getElementById('formCrearTipoVehiculo');
        if (formCrearTipoVehiculo && !formCrearTipoVehiculo.hasAttribute('data-setup')) {
            formCrearTipoVehiculo.addEventListener('submit', async function (e) {
                e.preventDefault();
                e.stopPropagation();
                await handleCrearTipoVehiculo(this);
            });
            formCrearTipoVehiculo.setAttribute('data-setup', 'true');
        }

        // Configurar formulario de eliminar tipo de vehículo
        const formEliminarTipoVehiculo = document.getElementById('formEliminarTipoVehiculo');
        if (formEliminarTipoVehiculo && !formEliminarTipoVehiculo.hasAttribute('data-setup')) {
            formEliminarTipoVehiculo.addEventListener('submit', async function (e) {
                e.preventDefault();
                e.stopPropagation();
                await handleEliminarTipoVehiculo(this);
            });
            formEliminarTipoVehiculo.setAttribute('data-setup', 'true');
        }

        // Configurar botones que abren modal de eliminar vehículo
        const btnsEliminarTipoVehiculo = document.querySelectorAll('[data-modal-toggle="eliminarTipoVehiculoModal"]');
        btnsEliminarTipoVehiculo.forEach(btn => {
            btn.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();

                const tipoSeleccionado = document.getElementById('TipoVehiculo')?.value;
                const eliminInput = document.getElementById('nombreTipoVehiculoEliminar');
                if (eliminInput) eliminInput.value = tipoSeleccionado;

                abrirModal('eliminarTipoVehiculoModal');
            });
        });

        // Configurar botones de abrir modal de crear vehículo
        const btnsCrearTipoVehiculo = document.querySelectorAll('[data-modal-toggle="tipoVehiculoModal"]');
        btnsCrearTipoVehiculo.forEach(btn => {
            btn.addEventListener('click', function (e) {
                e.preventDefault();
                e.stopPropagation();

                abrirModal('tipoVehiculoModal');
            });
        });
    }

    /**
     * Maneja la creación de tipo de servicio vía AJAX
     */
    async function handleCrearTipoServicio(form) {
        const nombreTipo = document.getElementById('nombreTipo')?.value?.trim();
        if (!nombreTipo) {
            showTableMessage('error', 'El nombre del tipo de servicio es obligatorio.');
            return;
        }

        try {
            const formData = new FormData(form);
            const response = await window.Peticiones.enviar(form.action, {
                method: 'POST',
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
                body: formData
            });

            const { ok, data } = await parseJsonSafe(response);
            const success = data?.success ?? ok;
            const message = data?.message ?? (success ? 'Tipo de servicio creado.' : 'No se pudo crear el tipo de servicio.');

            if (success) {
                if (data?.tipos) actualizarDropdownTipos('Tipo', data.tipos, nombreTipo);
                cerrarModal('defaultModal');
                form.reset();
                showTableMessage('success', message);
            } else {
                showTableMessage('error', message);
            }
        } catch (error) {
            console.error('Error:', error);
            showTableMessage('error', 'Error al crear el tipo de servicio.');
        }
    }

    /**
 * Maneja la creación de tipo de vehículo vía AJAX
 */
    async function handleCrearTipoVehiculo(form) {
        const nombreTipo = document.getElementById('nombreTipoVehiculo')?.value?.trim();
        const formatoPatente = document.getElementById('formatoPatenteServicio')?.value?.trim();
        const cantidadEmpleados = parseInt(document.getElementById('cantidadEmpleadosRequeridos')?.value) || 1;

        // Validaciones con notificación dentro del modal
        if (!nombreTipo) {
            showTipoVehiculoModalMessage('error', 'El nombre del tipo de vehículo es obligatorio.');
            return;
        }

        if (nombreTipo.length < 3) {
            showTipoVehiculoModalMessage('error', 'El nombre debe tener al menos 3 caracteres.');
            return;
        }

        if (!formatoPatente) {
            showTipoVehiculoModalMessage('error', 'El formato de patente es obligatorio.');
            return;
        }

        if (formatoPatente.length < 3) {
            showTipoVehiculoModalMessage('error', 'El formato debe tener al menos 3 caracteres.');
            return;
        }

        // ✅ NUEVA VALIDACIÓN: Verificar que el formato contenga al menos 'n' o 'l'
        const tieneCaracteresValidos = /[nl]/.test(formatoPatente.toLowerCase());
        if (!tieneCaracteresValidos) {
            showTipoVehiculoModalMessage('error', 'El formato debe contener al menos una "n" (número) o "l" (letra).');
            return;
        }

        // Validar cantidad de empleados
        if (cantidadEmpleados < 1 || cantidadEmpleados > 10) {
            showTipoVehiculoModalMessage('error', 'La cantidad de empleados debe estar entre 1 y 10.');
            return;
        }

        try {
            const formData = new FormData(form);
            const response = await window.Peticiones.enviar(form.action, {
                method: 'POST',
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
                body: formData
            });

            const { ok, data } = await parseJsonSafe(response);
            const success = data?.success ?? ok;
            const message = data?.message ?? (success ? 'Tipo de vehículo creado.' : 'No se pudo crear el tipo de vehículo.');

            if (success) {
                if (data?.tipos) actualizarDropdownTipos('TipoVehiculo', data.tipos, nombreTipo);
                cerrarModal('tipoVehiculoModal');
                form.reset();
                // Resetear el valor del campo de empleados a 1
                const empleadosInput = document.getElementById('cantidadEmpleadosRequeridos');
                if (empleadosInput) empleadosInput.value = '1';
                showTableMessage('success', message);
            } else {
                showTipoVehiculoModalMessage('error', message);
            }
        } catch (error) {
            console.error('Error:', error);
            showTipoVehiculoModalMessage('error', 'Error al crear el tipo de vehículo.');
        }
    }

    /**
     * Maneja la eliminación de tipo de servicio vía AJAX
     */
    async function handleEliminarTipoServicio(form) {
        const nombreTipo = document.getElementById('nombreTipoEliminar')?.value?.trim();
        if (!nombreTipo) {
            showTableMessage('error', 'Debe seleccionar un tipo de servicio.');
            return;
        }

        try {
            const formData = new FormData(form);
            const response = await window.Peticiones.enviar(form.action, {
                method: 'POST',
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
                body: formData
            });

            const { ok, data } = await parseJsonSafe(response);
            const success = data?.success ?? ok;
            const message = data?.message ?? (success ? 'Tipo de servicio desactivado.' : 'No se pudo desactivar el tipo de servicio.');

            if (success) {
                if (Array.isArray(data?.tipos)) actualizarDropdownTipos('Tipo', data.tipos);
                cerrarModal('eliminarTipoModal');
                form.reset();
                showTableMessage('success', message);
            } else {
                cerrarModal('eliminarTipoModal');
                showTableMessage('error', message);
            }
        } catch (error) {
            console.error('Error:', error);
            cerrarModal('eliminarTipoModal');
            showTableMessage('error', 'Error al desactivar el tipo de servicio.');
        }
    }

    /**
     * Maneja la eliminación de tipo de vehículo vía AJAX
     */
    async function handleEliminarTipoVehiculo(form) {
        const nombreTipo = document.getElementById('nombreTipoVehiculoEliminar')?.value?.trim();
        if (!nombreTipo) {
            showTableMessage('error', 'Debe seleccionar un tipo de vehículo.');
            return;
        }

        try {
            const formData = new FormData(form);
            const response = await window.Peticiones.enviar(form.action, {
                method: 'POST',
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
                body: formData
            });

            const { ok, data } = await parseJsonSafe(response);
            const success = data?.success ?? ok;
            const message = data?.message ?? (success ? 'Tipo de vehículo desactivado.' : 'No se pudo desactivar el tipo de vehículo.');

            if (success) {
                if (Array.isArray(data?.tipos)) actualizarDropdownTipos('TipoVehiculo', data.tipos);
                cerrarModal('eliminarTipoVehiculoModal');
                form.reset();
                showTableMessage('success', message);
            } else {
                cerrarModal('eliminarTipoVehiculoModal');
                showTableMessage('error', message);
            }
        } catch (error) {
            console.error('Error:', error);
            cerrarModal('eliminarTipoVehiculoModal');
            showTableMessage('error', 'Error al desactivar el tipo de vehículo.');
        }
    }

    /**
     * Actualiza un dropdown con nuevos tipos
     */
    function actualizarDropdownTipos(selectId, tipos, valorSeleccionado) {
        const select = document.getElementById(selectId);
        if (!select) return;

        // Limpiar opciones actuales
        select.innerHTML = '';

        // Agregar nuevas opciones
        tipos.forEach(tipo => {
            const option = document.createElement('option');
            option.value = tipo;
            option.textContent = tipo;
            if (tipo === valorSeleccionado) {
                option.selected = true;
            }
            select.appendChild(option);
        });
    }

    // Helper: obtiene la instancia Flowbite del modal
    function getFlowbiteModal(modalEl) {
        if (!modalEl || typeof window !== 'object' || typeof window.Modal === 'undefined') return null;

        // 🔒 NUEVO: backdrop 'static' y closable false para que NO se cierre clickeando fuera
        const opts = { backdrop: 'static', closable: false };

        // Flowbite 2.x expone getInstance y getOrCreateInstance
        if (typeof Modal.getInstance === 'function') {
            const existing = Modal.getInstance(modalEl);
            if (existing) return existing;
        }
        if (typeof Modal.getOrCreateInstance === 'function') {
            return Modal.getOrCreateInstance(modalEl, opts);
        }
        // Fallback
        try {
            return new Modal(modalEl, opts);
        } catch {
            return null;
        }
    }
    function abrirModal(modalId) {
        const modal = document.getElementById(modalId);
        if (!modal) return;

        try {
            const inst = getFlowbiteModal(modal);
            if (inst && typeof inst.show === 'function') {
                inst.show(); // Flowbite crea y gestiona su backdrop
                return;
            }
        } catch { /* no-op */ }

        // Fallback minimal
        modal.classList.remove('hidden');
        modal.setAttribute('aria-hidden', 'false');
    }
    /**
     * Cierra un modal garantizando que se quite el backdrop y se restaure el scroll
     */
    function cerrarModal(modalId) {
        const modal = document.getElementById(modalId);
        if (!modal) return;

        let closed = false;

        // 1) API de Flowbite
        try {
            const inst = getFlowbiteModal(modal);
            if (inst && typeof inst.hide === 'function') {
                inst.hide();
                closed = true;
            }
        } catch { /* no-op */ }

        // 2) Intentar cerrar haciendo click sobre el backdrop de Flowbite (si existe)
        try {
            const backdrop = document.querySelector('[modal-backdrop]');
            if (backdrop) {
                backdrop.click(); // Flowbite interpreta el click y oculta el modal
                closed = true;
            }
        } catch { /* no-op */ }

        // 3) Click sintético en cualquier botón con data-modal-hide="..."
        try {
            document.querySelectorAll(`[data-modal-hide="${modalId}"]`).forEach(btn => {
                btn.click();
                closed = true;
            });
        } catch { /* no-op */ }

        // 4) Fallback final: forzar hidden y limpiar overlays
        modal.classList.add('hidden');
        modal.setAttribute('aria-hidden', 'true');

        // Limpieza de overlays y scroll
        document.querySelectorAll('[modal-backdrop]').forEach(b => b.remove());
        document.body.classList.remove('overflow-hidden');
    }
    // 4) NUEVO: helper para parsear JSON de forma segura (evita "primer intento fallido" si el servidor no devuelve JSON)
    async function parseJsonSafe(response) {
        try {
            const ct = response.headers.get('content-type') || '';
            if (ct.includes('application/json')) {
                const data = await response.json();
                return { ok: response.ok, data };
            }
            const text = await response.text();
            if (!text) return { ok: response.ok, data: null };
            try {
                return { ok: response.ok, data: JSON.parse(text) };
            } catch {
                return { ok: response.ok, data: null };
            }
        } catch {
            return { ok: response.ok, data: null };
        }
    }
    /**
    * Muestra un mensaje dentro del modal de tipo vehículo
    */
    function showTipoVehiculoModalMessage(type, message, disappearMs = 5000) {
        return window.Notificaciones.mostrar(message, type);
    }
    // =====================================
    // AJAX Y MENSAJES
    // =====================================
    /**
     * Construye HTML para alertas del servicio
     */
    function buildServicioAlert(type, msg) {
        const colorMap = {
            'success': { bg: 'green-50', text: 'green-800', darkText: 'green-400', border: 'green-300' },
            'info': { bg: 'blue-50', text: 'blue-800', darkText: 'blue-400', border: 'blue-300' },
            'error': { bg: 'red-50', text: 'red-800', darkText: 'red-400', border: 'red-300' }
        };

        const color = colorMap[type] || colorMap.error;

        return `<div id="servicio-inline-alert"
                    class="servicio-inline-alert opacity-100 transition-opacity duration-700
                           p-4 mb-4 text-sm rounded-lg border
                           bg-${color.bg} text-${color.text} border-${color.border}
                           dark:bg-gray-800 dark:text-${color.darkText}">
                    ${escapeHtml(msg)}
                </div>`;
    }

    /**
     * Muestra un mensaje en el formulario con auto-ocultado
     */
    function showServicioMessage(type, msg, disappearMs = 5000) {
        return window.Notificaciones.mostrar(msg, type);
    }

    /**
     * Oculta el mensaje del servicio inmediatamente
     */
    function hideServicioMessage() {
        const alertEl = document.getElementById('servicio-inline-alert');
        if (alertEl) {
            if (servicioMsgTimeout) {
                clearTimeout(servicioMsgTimeout);
                servicioMsgTimeout = null;
            }
            alertEl.classList.add('opacity-0');
            setTimeout(() => {
                if (alertEl.parentElement) alertEl.remove();
            }, 400);
        }
    }

    /**
     * Muestra mensaje relacionado con la tabla
     */
    function showTableMessage(type, msg, disappearMs = 5000) {
        return window.Notificaciones.mostrar(msg, type);
    }

    // =====================================
    // FUNCIONES AUXILIARES PRIVADAS
    // =====================================

    /**
     * Limpia modal de tipo de servicio
     */
    function limpiarModalTipoServicio() {
        const nombreTipo = document.getElementById('nombreTipo');
        if (nombreTipo) nombreTipo.value = '';
    }

    /**
     * Limpia modal de tipo de vehículo
     */
    function limpiarModalTipoVehiculo() {
        const nombreInput = document.getElementById('nombreTipoVehiculo');
        const formatoInput = document.getElementById('formatoPatenteServicio');
        const empleadosInput = document.getElementById('cantidadEmpleadosRequeridos');
        if (nombreInput) nombreInput.value = '';
        if (formatoInput) formatoInput.value = '';
        if (empleadosInput) empleadosInput.value = '1';

        // Limpiar mensajes
        const messagesContainer = document.getElementById('tipo-vehiculo-modal-messages');
        if (messagesContainer) messagesContainer.innerHTML = '';
    }

    // =====================================
    // FUNCIONES GLOBALES (llamadas desde HTML)
    // =====================================

    /**
     * Limpia todos los campos del formulario
     */
    window.clearForm = function () {
        const fieldActions = [
            { id: 'Id', action: field => field.value = '' },
            { id: 'Nombre', action: field => field.value = '' },
            { id: 'Precio', action: field => field.value = '' },
            { id: 'Tipo', action: field => field.selectedIndex = 0 },
            { id: 'TipoVehiculo', action: field => field.selectedIndex = 0 },
            { id: 'TiempoEstimado', action: field => field.value = '' },
            { id: 'Descripcion', action: field => field.value = '' }
        ];

        fieldActions.forEach(item => {
            const field = document.getElementById(item.id);
            if (field) item.action(field);
        });
    };
    /**
     * Limpia filtros propios de la vista de Servicios y recarga la tabla
     * - Delegamos la restauración del estado "Activo" al clearAllFilters global
     * - Limpiamos otros campos del formulario sin tocar los checkboxes de estados
     * - Reseteamos búsqueda y estado interno
     * - Cerramos dropdown si está abierto
     * - Removemos parámetros de la URL (history.replaceState)
     */
    window.clearServicioFilters = function () {
        const filterForm = document.getElementById('filterForm');

        if (filterForm) {
            // Limpiar inputs de texto / number / search que NO sean los de estados
            filterForm.querySelectorAll('input').forEach(inp => {
                const type = (inp.type || '').toLowerCase();
                if (inp.name === 'estados') return; // mantener estados para que clearAllFilters los gestione
                if (['hidden', 'submit', 'button', 'checkbox', 'radio'].includes(type)) return;
                inp.value = '';
            });

            // Limpiar checkboxes distintos a 'estados' (si hubiera otros)
            filterForm.querySelectorAll('input[type="checkbox"]').forEach(cb => {
                if (cb.name !== 'estados') cb.checked = false;
            });

            // Limpiar selects (si el panel tiene alguno distinto a estados)
            filterForm.querySelectorAll('select').forEach(sel => {
                sel.selectedIndex = 0;
            });
        }

        // Restaurar estados (marca "Activo" según lógica global)
        if (typeof window.clearAllFilters === 'function') {
            window.clearAllFilters();
        }

        // Limpiar búsqueda y estado interno
        const searchInput = document.getElementById('simple-search');
        if (searchInput) searchInput.value = '';
        currentSearchTerm = '';

        // Cerrar dropdown de filtros si está abierto
        const filterDropdown = document.getElementById('filterDropdown');
        if (filterDropdown && !filterDropdown.classList.contains('hidden')) {
            filterDropdown.classList.add('hidden');
        }

        // Limpiar parámetros de la URL (solo deja la ruta base)
        if (window.history && typeof window.history.replaceState === 'function') {
            window.history.replaceState(null, '', window.location.pathname);
        }
        // Re-inicializar lógica de filtros tras limpieza
        window.CommonUtils?.setupDefaultFilterForm?.();
        if (typeof initDropdowns === 'function') { initDropdowns(); }
        // Recargar tabla con página 1 y filtros limpios
        reloadServicioTable(1);

        showTableMessage('info', 'Filtros restablecidos.');
    };

    /**
     * Carga formulario de servicio via AJAX
     */
    window.loadServicioForm = function (id) {
        const url = '/Servicio/FormPartial' + (id ? ('?id=' + encodeURIComponent(id)) : '');

        window.Peticiones.enviar(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
    .then(r => r.text())
        .then(html => {
    document.getElementById('servicio-form-container').innerHTML = html;
            setupFormValidation();
            const form = document.querySelector('#servicio-form-container form[data-validate="true"]');
            if (form && window.FormValidation) window.FormValidation.init(form);

            const desc = document.getElementById('Descripcion');
    if (desc) window.SiteModule?.autoGrow(desc);

       const isEdit = !!document.getElementById('Id')?.value;
      const titleSpan = document.getElementById('form-title');
            if (titleSpan) {
titleSpan.textContent = isEdit ? 'Editando un Servicio' : 'Registrando un Servicio';
   }

            // Proteger ambos selects
            protegerTipoVehiculoEnEdicion();
            protegerTipoServicioEnEdicion();
            renderServicioRecipeList();
            actualizarVisibilidadReceta();
            window.initPrecioProgramadoForm?.();

const accordionBody = document.getElementById('accordion-flush-body-1');
    const accordionInstance = window.FlowbiteInstances?.getInstance('Accordion', 'accordion-flush');
    if (accordionInstance) {
        if (isEdit) accordionInstance.open('#accordion-flush-body-1');
        else accordionInstance.close('#accordion-flush-body-1');
    } else if (accordionBody) {
        accordionBody.classList.toggle('hidden', !isEdit);
        const button = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
        button?.setAttribute('aria-expanded', String(isEdit));
    }

    // NUEVO: Scroll automático hacia el formulario si es edición
    if (isEdit) {
        setTimeout(() => {
            const formContainer = document.getElementById('accordion-flush');
            if (formContainer) {
         formContainer.scrollIntoView({ behavior: 'smooth', block: 'start' });
             }
        }, 100);
      }
     })
        .catch(e => console.error('Error cargando formulario:', e));
};

    /**
     * Envía formulario de servicio via AJAX
     */
    window.submitServicioAjax = function (form) {
    const wasEdit = !!form.querySelector('#Id')?.value;
    const formData = new FormData(form);

    window.Peticiones.enviar(form.action, {
        method: 'POST',
        body: formData,
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    })
        .then(resp => {
            const valid = resp.headers.get('X-Form-Valid') === 'true';
            const msg = resp.headers.get('X-Form-Message');
            return resp.text().then(html => ({ html, valid, msg }));
        })
            .then(result => {
                document.getElementById('servicio-form-container').innerHTML = result.html;
                setupFormValidation();
                const replacementForm = document.querySelector('#servicio-form-container form[data-validate="true"]');
                if (replacementForm && window.FormValidation) window.FormValidation.init(replacementForm);

                const desc = document.getElementById('Descripcion');
                if (desc) window.SiteModule?.autoGrow(desc);

                const isEdit = !!document.getElementById('Id')?.value;
                const titleSpan = document.getElementById('form-title');
                if (titleSpan) {
                    titleSpan.textContent = isEdit ? 'Editando un Servicio' : 'Registrando un Servicio';
                }

                // Proteger ambos selects
                protegerTipoVehiculoEnEdicion();
                protegerTipoServicioEnEdicion(); // AGREGAR ESTA LÍNEA
                renderServicioRecipeList();
                actualizarVisibilidadReceta();
                window.initPrecioProgramadoForm?.();

                if (result.valid) {
                    showServicioMessage('success', result.msg || 'Operación exitosa.', 4000);
                    reloadServicioTable(1, { silent: false });
                    const formContainer = document.getElementById('servicio-form-container');
                    const accordion = document.getElementById('accordion-flush');
                    if (wasEdit && formContainer?.dataset.canCreate !== 'true') {
                        formContainer.innerHTML = '<p class="p-4 text-sm text-gray-500 dark:text-gray-400">Edición guardada. No tiene permiso para registrar servicios.</p>';
                        accordion?.classList.add('hidden');
                    }
                } else {
                    const summary = document.getElementById('servicio-validation-summary');
                    if (summary && summary.textContent.trim().length > 0) {
                        summary.classList.remove('hidden');
                    }
                    showServicioMessage('error', 'Revise los errores del formulario.', 8000);
                }
            })
            .catch(e => {
                showServicioMessage('error', 'Error de comunicación con el servidor.', 8000);
            });

        return false;
    };

    /**
     * Abre modal de confirmación para servicios
     */
    window.openServicioConfirmModal = function (tipoAccion, id, nombre) {
        const modal = document.getElementById('servicioConfirmModal');
        const title = document.getElementById('servicioConfirmTitle');
        const msg = document.getElementById('servicioConfirmMessage');
        const submitBtn = document.getElementById('servicioConfirmSubmit');
        const form = document.getElementById('servicioConfirmForm');
        const idInput = document.getElementById('servicioConfirmId');
        const iconWrapper = document.getElementById('servicioConfirmIconWrapper');
        const icon = document.getElementById('servicioConfirmIcon');

        idInput.value = id;

        if (tipoAccion === 'desactivar') {
            configureDeactivateModal(title, msg, form, submitBtn, iconWrapper, icon, nombre);
        } else {
            configureReactivateModal(title, msg, form, submitBtn, iconWrapper, icon, nombre);
        }

        abrirModal('servicioConfirmModal');
    };

    /**
     * Cierra modal de confirmación
     */
    window.closeServicioConfirmModal = function () {
        // Ocultar con Flowbite (remueve backdrop y restaura scroll)
        cerrarModal('servicioConfirmModal');
    };

    /**
     * Envía cambio de estado de servicio
     */
    window.submitServicioEstado = function (form) {
        const formData = new FormData(form);

        window.Peticiones.enviar(form.action, {
            method: 'POST',
            body: formData,
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
            .then(r => r.json())
            .then(data => {
                window.closeServicioConfirmModal();

                if (data.success) {
                    showTableMessage('success', data.message);
                } else {
                    showTableMessage('error', data.message);
                }

                reloadServicioTable(getCurrentTablePage());
            })
            .catch(e => {
                showTableMessage('error', 'Error procesando la operación.');
            });

        return false;
    };

    // =====================================
    // FUNCIONES GLOBALES DE ORDENAMIENTO
    // =====================================
    window.sortTable = function (sortBy) {
        sortTable(sortBy);
    };

    window.reloadServicioTable = function (page) {
        reloadServicioTable(page);
    };

    window.getCurrentTablePage = function () {
        return getCurrentTablePage();
    };

    // =====================================
    // CONFIGURAR MODALES (AUXILIARES)
    // =====================================
    function configureDeactivateModal(title, msg, form, submitBtn, iconWrapper, icon, nombre) {
        title.textContent = 'Desactivar Servicio';
        msg.innerHTML = '¿Confirma desactivar el servicio <strong>' + (window.SiteModule?.escapeHtml(nombre) || nombre) + '</strong>?';
        form.action = '/Servicio/DeactivateServicio';
        submitBtn.textContent = 'Desactivar';
        submitBtn.className = 'py-2 px-3 text-sm font-medium text-center text-white bg-red-600 rounded-lg hover:bg-red-700 focus:ring-4 focus:outline-none focus:ring-red-300 dark:bg-red-500 dark:hover:bg-red-600 dark:focus:ring-red-900';

        iconWrapper.className = 'w-12 h-12 rounded-full bg-red-100 dark:bg-red-900 p-2 flex items-center justify-center mx-auto mb-3.5';
        icon.setAttribute('fill', 'currentColor');
        icon.setAttribute('viewBox', '0 0 20 20');
        icon.setAttribute('class', 'w-8 h-8 text-red-600 dark:text-red-400');
        icon.innerHTML = `<path fill-rule="evenodd" d="M10 18a8 8 0 100-16 8 8 0 000 16zm3.707-11.293a1 1 0 00-1.414-1.414L10 7.586 7.707 5.293a1 1 0 00-1.414 1.414L8.586 10l-2.293 2.293a1 1 0 001.414 1.414L10 12.414l2.293 2.293a1 1 0 001.414-1.414L11.414 10l2.293-2.293z" clip-rule="evenodd"/>`;
    }

    function configureReactivateModal(title, msg, form, submitBtn, iconWrapper, icon, nombre) {
        title.textContent = 'Reactivar Servicio';
        msg.innerHTML = '¿Confirma reactivar el servicio <strong>' + (window.SiteModule?.escapeHtml(nombre) || escapeHtml(nombre)) + '</strong>?';
        form.action = '/Servicio/ReactivateServicio';
        submitBtn.textContent = 'Reactivar';
        submitBtn.className = 'py-2 px-3 text-sm font-medium text-center text-white bg-green-600 rounded-lg hover:bg-green-700 focus:ring-4 focus:outline-none focus:ring-green-300 dark:bg-green-500 dark:hover:bg-green-600 dark:focus:ring-green-900';

        iconWrapper.className = 'w-12 h-12 rounded-full bg-green-100 dark:bg-green-900 p-2 flex items-center justify-center mx-auto mb-3.5';
        icon.setAttribute('fill', 'currentColor');
        icon.setAttribute('viewBox', '0 0 24 24');
        icon.setAttribute('class', 'w-8 h-8 text-green-500 dark:text-green-400');
        icon.innerHTML = `<path fill-rule="evenodd" d="M2.25 12c0-5.385 4.365-9.75 9.75-9.75s9.75 4.365 9.75 9.75-4.365 9.75-9.75 9.75S2.25 17.385 2.25 12Zm13.36-1.814a.75.75 0 1 0-1.22-.872l-3.236 4.53L9.53 12.22a.75.75 0 0 0-1.06 1.06l2.25 2.25a.75.75 0 0 0 1.14-.094l3.75-5.25Z" clip-rule="evenodd"/>`;
    }

    // Exportar funciones globalmente
    window.limpiarModalTipoServicio = limpiarModalTipoServicio;
    window.limpiarModalTipoVehiculo = limpiarModalTipoVehiculo;
    window.cerrarModal = cerrarModal;

    // =====================================
    // PROTECCIÓN TIPO VEHÍCULO EN EDICIÓN
    // =====================================

    /**
     * Protege el campo TipoVehiculo en modo edición
     */
    function protegerTipoVehiculoEnEdicion() {
        const tipoVehiculoSelect = document.getElementById('TipoVehiculo');
        const form = document.getElementById('servicio-form');

        if (!tipoVehiculoSelect || !form) return;

        const isEdit = form.dataset.edit === 'True' || form.dataset.edit === 'true';

        if (isEdit) {
            // 1. Deshabilitar el select
            tipoVehiculoSelect.disabled = true;

            // 2. Aplicar estilos visuales
            tipoVehiculoSelect.classList.add('cursor-not-allowed', 'opacity-60');

            // 3. Prevenir cualquier intento de cambio mediante eventos
            ['change', 'input', 'click', 'mousedown', 'keydown'].forEach(eventType => {
                tipoVehiculoSelect.addEventListener(eventType, function (e) {
                    e.preventDefault();
                    e.stopPropagation();
                    e.stopImmediatePropagation();
                    return false;
                }, true);
            });

            // 4. Congelar la propiedad disabled
            try {
                Object.defineProperty(tipoVehiculoSelect, 'disabled', {
                    value: true,
                    writable: false,
                    configurable: false
                });
            } catch (e) {
                console.log('No se pudo congelar la propiedad disabled, pero el select está protegido por eventos');
            }

            // 5. Marcar como protegido
            tipoVehiculoSelect.dataset.protected = 'true';

            // 6. Deshabilitar también los botones de agregar/eliminar tipo de vehículo
            const btnAgregar = document.querySelector('[data-modal-target="tipoVehiculoModal"]');
            const btnEliminar = document.querySelector('[data-modal-target="eliminarTipoVehiculoModal"]');

            if (btnAgregar) {
                btnAgregar.disabled = true;
                btnAgregar.classList.add('opacity-50', 'cursor-not-allowed');
                btnAgregar.onclick = (e) => { e.preventDefault(); return false; };
            }

            if (btnEliminar) {
                btnEliminar.disabled = true;
                btnEliminar.classList.add('opacity-50', 'cursor-not-allowed');
                btnEliminar.onclick = (e) => { e.preventDefault(); return false; };
            }
        }
    }

    // =====================================
    // PROTECCIÓN TIPO SERVICIO EN EDICIÓN
    // =====================================

    /**
     * Protege el campo Tipo (Tipo de Servicio) en modo edición
     */
    function protegerTipoServicioEnEdicion() {
        const tipoServicioSelect = document.getElementById('Tipo');
        const form = document.getElementById('servicio-form');

        if (!tipoServicioSelect || !form) return;

        const isEdit = form.dataset.edit === 'True' || form.dataset.edit === 'true';

        if (isEdit) {
            // 1. Deshabilitar el select
            tipoServicioSelect.disabled = true;

            // 2. Aplicar estilos visuales
            tipoServicioSelect.classList.add('cursor-not-allowed', 'opacity-60');

            // 3. Prevenir cualquier intento de cambio mediante eventos
            ['change', 'input', 'click', 'mousedown', 'keydown'].forEach(eventType => {
                tipoServicioSelect.addEventListener(eventType, function (e) {
                    e.preventDefault();
                    e.stopPropagation();
                    e.stopImmediatePropagation();
                    return false;
                }, true);
            });

            // 4. Congelar la propiedad disabled
            try {
                Object.defineProperty(tipoServicioSelect, 'disabled', {
                    value: true,
                    writable: false,
                    configurable: false
                });
            } catch (e) {
                console.log('No se pudo congelar la propiedad disabled del tipo de servicio, pero está protegido por eventos');
            }

            // 5. Marcar como protegido
            tipoServicioSelect.dataset.protected = 'true';

            // 6. Deshabilitar también los botones de agregar/eliminar tipo de servicio
            const btnAgregar = document.querySelector('[data-modal-target="defaultModal"]');
            const btnEliminar = document.querySelector('[data-modal-target="eliminarTipoModal"]');

            if (btnAgregar) {
                btnAgregar.disabled = true;
                btnAgregar.classList.add('opacity-50', 'cursor-not-allowed');
                btnAgregar.onclick = (e) => { e.preventDefault(); return false; };
            }

            if (btnEliminar) {
                btnEliminar.disabled = true;
                btnEliminar.classList.add('opacity-50', 'cursor-not-allowed');
                btnEliminar.onclick = (e) => { e.preventDefault(); return false; };
            }
        }
    }

    // =====================================
    // GESTIÓN DE ETAPAS
    // =====================================

    /**
     * Variable global para almacenar las etapas en memoria
     */
    let etapasEnMemoria = [];
    let originalEtapasSnapshot = [];

    function actualizarVisibilidadReceta() {
        let etapas = [];
        try { etapas = JSON.parse(document.getElementById('etapas-json')?.value || '[]'); } catch { }
        document.getElementById('servicio-receta-container')?.classList.toggle('hidden', Array.isArray(etapas) && etapas.length > 0);
    }

    /**
     * Abre el modal de gestión de etapas
     */
    window.openEtapasModal = function () {
        // Cargar etapas existentes desde el input hidden
        const etapasJson = document.getElementById('etapas-json')?.value || '[]';
        try {
            etapasEnMemoria = JSON.parse(etapasJson);
        } catch (e) {
            etapasEnMemoria = [];
        }

        // Guardar snapshot para poder descartar cambios al cancelar
        try {
            originalEtapasSnapshot = JSON.parse(JSON.stringify(etapasEnMemoria));
        } catch {
            originalEtapasSnapshot = Array.isArray(etapasEnMemoria) ? [...etapasEnMemoria] : [];
        }

        // Renderizar lista de etapas
        renderEtapasList();

        // Mostrar modal con Flowbite (crea y maneja el backdrop)
        abrirModal('etapasModal');

        // Configurar el listener para Enter y validación de nombre
        const inputNombre = document.getElementById('nuevaEtapaNombre');
        if (inputNombre && !inputNombre.hasAttribute('data-keypress-setup')) {
            inputNombre.addEventListener('keypress', handleEtapaInputKeyPress);
            inputNombre.setAttribute('data-keypress-setup', 'true');
        }
        setupEtapaNombreValidation();

        setTimeout(() => inputNombre?.focus(), 50);
    };

    /**
     * Cierra el modal de gestión de etapas y guarda los cambios
     */
    window.closeEtapasModal = function () {
        // Guardar etapas en el input hidden
        const etapasJson = JSON.stringify(etapasEnMemoria);
        const hiddenInput = document.getElementById('etapas-json');
        if (hiddenInput) {
            hiddenInput.value = etapasJson;
        }
        actualizarVisibilidadReceta();

        // Actualizar contador
        const countSpan = document.getElementById('etapas-count');
        if (countSpan) {
            countSpan.textContent = etapasEnMemoria.length;
        }

        // Cerrar modal usando Flowbite (remueve backdrop y restaura scroll)
        cerrarModal('etapasModal');

        // Limpiar input
        const inputNombre = document.getElementById('nuevaEtapaNombre');
        if (inputNombre) {
            inputNombre.value = '';
        }
    };

    /**
     * Agrega una nueva etapa a la lista
     */
    window.agregarEtapa = function () {
        const inputNombre = document.getElementById('nuevaEtapaNombre');
        if (!inputNombre) return;
        const nombre = inputNombre.value.trim();
        if (!nombre) {
            showTableMessage('error', 'Debe ingresar un nombre para la etapa.');
            inputNombre.classList.add('border-red-500');
            inputNombre.focus();
            return;
        }
        if (nombre.length < 3) {
            showTableMessage('error', 'El nombre de la etapa debe tener al menos 3 caracteres.');
            inputNombre.classList.add('border-red-500');
            inputNombre.focus();
            return;
        }
        const regex = /^[a-zA-ZáéíóúÁÉÍÓÚñÑüÜ\s]+$/;
        if (!regex.test(nombre)) {
            showTableMessage('error', 'El nombre solo puede contener letras, espacios y acentos.');
            inputNombre.classList.add('border-red-500');
            inputNombre.focus();
            return;
        }

        // Crear nueva etapa
        const nuevaEtapa = {
            Id: 'etapa-' + Date.now() + '-' + Math.random().toString(36).substr(2, 9),
            Nombre: nombre
        };

        // Agregar a la lista en memoria
        etapasEnMemoria.push(nuevaEtapa);

        // Re-renderizar lista
        renderEtapasList();

        // Limpiar input
        inputNombre.value = '';
        inputNombre.classList.remove('border-red-500');
        inputNombre.focus();
    };

    /**
     * Elimina una etapa de la lista
     */
    window.eliminarEtapa = function (etapaId) {
        const etapa = etapasEnMemoria.find(e => e.Id === etapaId);
        if (etapa?.Receta?.length) {
            showTableMessage('error', 'Quite la receta de la etapa antes de eliminarla.');
            return;
        }
        etapasEnMemoria = etapasEnMemoria.filter(e => e.Id !== etapaId);
        renderEtapasList();
    };

    window.editarRecetaEtapa = function (etapaId) {
        const etapa = etapasEnMemoria.find(e => e.Id === etapaId);
        if (!etapa) return;
        openRecipeEditor(etapa);
    };

    let recetaEditorTarget = null;
    let recetaEditorOriginal = [];
    let recetaEditorReturnFocus = null;
    let recetaEditorStageId = null;

    window.openServicioRecipeEditor = function () {
        const input = document.getElementById('RecetaJson');
        let receta = [];
        try { receta = JSON.parse(input?.value || '[]'); } catch { receta = []; }
        recetaEditorTarget = { Receta: receta };
        openRecipeEditor(recetaEditorTarget);
    };

    function syncRecipeAvailableOptions() {
        const items = recetaEditorTarget?.Receta || [];
        const selectedProductIds = new Set(items.filter(x => x.Modalidad !== 'Tipo' && x.InsumoId).map(x => x.InsumoId));
        const selectedTipoIds = new Set(items.filter(x => x.Modalidad === 'Tipo' && x.TipoId).map(x => x.TipoId));

        const insumoSelect = document.getElementById('recetaInsumo');
        if (insumoSelect && insumoSelect.options) {
            Array.from(insumoSelect.options).forEach(opt => {
                if (!opt.value) return;
                const used = selectedProductIds.has(opt.value);
                opt.disabled = used;
                opt.hidden = used;
            });
        }

        const tipoSelect = document.getElementById('recetaTipo');
        if (tipoSelect && tipoSelect.options) {
            Array.from(tipoSelect.options).forEach(opt => {
                if (!opt.value) return;
                const protegido = opt.dataset?.protegido === 'true';
                const used = protegido || selectedTipoIds.has(opt.value);
                opt.disabled = used;
                opt.hidden = used;
            });
        }

        const searchInput = document.getElementById('recetaInsumoSearch');
        const dropdown = document.getElementById('recetaInsumoDropdown');
        if (dropdown && typeof dropdown.querySelectorAll === 'function') {
            const term = (searchInput?.value || '').trim().toLocaleLowerCase('es');
            dropdown.querySelectorAll('[data-receta-insumo-option]').forEach(btn => {
                const used = selectedProductIds.has(btn.dataset.id);
                const text = `${btn.dataset.nombre || ''} ${btn.dataset.categoriaTipo || ''}`.toLocaleLowerCase('es');
                const hide = used || (Boolean(term) && !text.includes(term));
                btn.hidden = hide;
                btn.disabled = used;
                if (typeof btn.classList?.toggle === 'function') btn.classList.toggle('hidden', hide);
            });
            dropdown.querySelectorAll('[data-receta-insumo-group]').forEach(group => {
                if (typeof group.querySelectorAll === 'function') {
                    const allHidden = !Array.from(group.querySelectorAll('[data-receta-insumo-option]')).some(o => !o.hidden);
                    group.hidden = allHidden;
                    if (typeof group.classList?.toggle === 'function') group.classList.toggle('hidden', allHidden);
                }
            });
        }
    }

    if (typeof document.addEventListener === 'function') {
        document.addEventListener('focusin', event => {
            if (event.target?.id !== 'recetaInsumoSearch') return;
            syncRecipeAvailableOptions();
            document.getElementById('recetaInsumoDropdown')?.classList?.remove('hidden');
        });
        document.addEventListener('input', event => {
            if (event.target?.id !== 'recetaInsumoSearch') return;
            const select = document.getElementById('recetaInsumo');
            if (select && select.value) {
                const currentOpt = Array.from(select.options || []).find(o => o.value === select.value);
                if (!currentOpt || currentOpt.dataset?.nombre !== event.target.value) {
                    select.value = '';
                    actualizarUnidadesReceta();
                }
            }
            syncRecipeAvailableOptions();
            document.getElementById('recetaInsumoDropdown')?.classList?.remove('hidden');
        });
        document.addEventListener('click', event => {
            const optionBtn = event.target?.closest?.('[data-receta-insumo-option]');
            if (optionBtn && !optionBtn.disabled) {
                const select = document.getElementById('recetaInsumo');
                const search = document.getElementById('recetaInsumoSearch');
                const dropdown = document.getElementById('recetaInsumoDropdown');
                if (select) {
                    select.value = optionBtn.dataset.id;
                    const idx = Array.from(select.options || []).findIndex(o => o.value === optionBtn.dataset.id);
                    if (idx >= 0) {
                        select.selectedIndex = idx;
                        if ('selectedOptions' in select && !select.selectedOptions?.length) {
                            // native browser updates selectedOptions automatically
                        }
                    }
                }
                if (search) search.value = optionBtn.dataset.nombre || '';
                dropdown?.classList?.add('hidden');
                actualizarUnidadesReceta();
                return;
            }
            const picker = document.getElementById('recetaInsumoPicker');
            if (picker && !picker.contains?.(event.target)) {
                document.getElementById('recetaInsumoDropdown')?.classList?.add('hidden');
            }
        });
    }

    function openRecipeEditor(target) {
        recetaEditorTarget = target;
        recetaEditorOriginal = JSON.parse(JSON.stringify(target.Receta || []));
        recetaEditorReturnFocus = document.activeElement;
        recetaEditorStageId = target.Id || null;
        const search = document.getElementById('recetaInsumoSearch');
        if (search) search.value = '';
        document.getElementById('recetaInsumoDropdown')?.classList?.add('hidden');
        renderRecipeEditor();
        syncRecipeAvailableOptions();
        // Suspend the stage modal without calling openEtapasModal again: that reloads
        // the hidden JSON and would discard the unsaved stage draft.
        if (recetaEditorStageId) cerrarModal('etapasModal');
        abrirModal('recetaEditorModal');
        document.getElementById('recetaModalidad')?.focus();
    }

    document.addEventListener('keydown', function (event) {
        if (event.key === 'Escape' && recetaEditorTarget) {
            event.preventDefault();
            event.stopImmediatePropagation();
            window.closeRecipeEditor(false);
        }
    }, true);

    window.closeRecipeEditor = function (save) {
        if (!recetaEditorTarget) return;
        if (save) {
            const select = document.getElementById(document.getElementById('recetaModalidad')?.value === 'Tipo' ? 'recetaTipo' : 'recetaInsumo');
            const dose = document.getElementById('recetaDosis')?.value;
            if ((select?.value || dose) && !addRecipeItem()) return;
            if (recetaEditorTarget.Receta) {
                if (recetaEditorTarget.Id) renderEtapasList();
                else {
                    const input = document.getElementById('RecetaJson');
                    if (input) input.value = JSON.stringify(recetaEditorTarget.Receta);
                    renderServicioRecipeList();
                }
            }
        } else {
            recetaEditorTarget.Receta = recetaEditorOriginal;
        }
        cerrarModal('recetaEditorModal');
        // Discard uncommitted controls on either exit so they cannot leak into
        // another recipe, including when the user cancels.
        document.getElementById('recetaModalidad').value = 'Producto';
        document.getElementById('recetaInsumo').value = '';
        const recetaInsumoSearch = document.getElementById('recetaInsumoSearch');
        if (recetaInsumoSearch) recetaInsumoSearch.value = '';
        document.getElementById('recetaInsumoDropdown')?.classList?.add('hidden');
        document.getElementById('recetaTipo').value = '';
        document.getElementById('recetaDosis').value = '';
        cambiarModalidadReceta();
        if (recetaEditorStageId) {
            abrirModal('etapasModal');
            const button = [...document.querySelectorAll('#etapas-list button[onclick^="editarRecetaEtapa("]')]
                .find(el => el.getAttribute('onclick') === `editarRecetaEtapa('${recetaEditorStageId}')`);
            (button || document.getElementById('nuevaEtapaNombre'))?.focus();
        } else {
            recetaEditorReturnFocus?.focus();
        }
        recetaEditorTarget = null;
        recetaEditorStageId = null;
        recetaEditorReturnFocus = null;
    };

    window.cambiarModalidadReceta = function () {
        const tipo = document.getElementById('recetaModalidad').value === 'Tipo';
        document.getElementById('recetaTipoGrupo').classList.toggle('hidden', !tipo);
        document.getElementById('recetaInsumoGrupo').classList.toggle('hidden', tipo);
        actualizarUnidadesReceta();
    };
    window.actualizarUnidadesReceta = function () {
        const tipo = document.getElementById('recetaModalidad').value === 'Tipo';
        const select = document.getElementById(tipo ? 'recetaTipo' : 'recetaInsumo');
        const categoria = select.selectedOptions[0]?.dataset.categoria;
        let unidades = {}; try { unidades = JSON.parse(document.getElementById('unidades-receta-json').value || '{}'); } catch { }
        const unidad = document.getElementById('recetaUnidad');
        unidad.replaceChildren(new Option('Seleccionar unidad', ''));
        const disponibles = unidades[categoria] || [];
        if (categoria === 'Volumen') {
            const codigos = new Set(disponibles.map(u => u.trim().toLowerCase()));
            if ([...codigos].some(u => normalizarUnidadReceta(u) === 'l')) unidad.add(new Option('L (Litros)', 'l'));
            if ([...codigos].some(u => normalizarUnidadReceta(u) === 'ml')) unidad.add(new Option('ml (Mililitros)', 'ml'));
            if (codigos.has('cm3')) unidad.add(new Option('cm³ (Centímetros cúbicos)', 'cm3'));
            return;
        }
        const vistos = new Set();
        disponibles.forEach(u => {
            const canonica = normalizarUnidadReceta(u);
            if (vistos.has(canonica)) return;
            vistos.add(canonica);
            unidad.add(new Option(etiquetaUnidadReceta(canonica), canonica));
        });
        const esConteo = categoria === 'Unidades' || [...disponibles].some(u => ['unidad', 'unidades', 'u'].includes(u.trim().toLowerCase()));
        const doseInput = document.getElementById('recetaDosis');
        if (doseInput) {
            doseInput.step = esConteo ? '1' : '0.0001';
            doseInput.min = esConteo ? '1' : '0.0001';
        }
    };
    // Mirrors ConversionUnidadesService.NormalizarUnidad; unknown codes remain untouched.
    function normalizarUnidadReceta(unidad) {
        const key = unidad.trim().toLowerCase();
        return ({ ml: 'ml', mililitro: 'ml', mililitros: 'ml', cm3: 'ml', cc: 'ml', l: 'l', lt: 'l', litro: 'l', litros: 'l', mg: 'mg', miligramo: 'mg', miligramos: 'mg', g: 'g', gr: 'g', gramo: 'g', gramos: 'g', kg: 'kg', kilo: 'kg', kilogramo: 'kg', kilogramos: 'kg', unidad: 'unidad', unidades: 'unidad', u: 'unidad' })[key] || unidad;
    }
    function etiquetaUnidadReceta(unidad) {
        if (unidad.trim().toLowerCase() === 'cm3') return 'cm³ (Centímetros cúbicos)';
        const canonical = normalizarUnidadReceta(unidad);
        return ({ ml: 'ml (Mililitros)', l: 'L (Litros)', mg: 'mg (Miligramos)', g: 'g (Gramos)', kg: 'kg (Kilogramos)', unidad: 'u (Unidades)' })[canonical] || unidad;
    }
    // La etiqueta es solo presentación; el valor sigue siendo la unidad canónica.
    function unidadRecetaVisible(unidad) {
        return etiquetaUnidadReceta(unidad || '');
    };
    function addRecipeItem() {
        const modalidad = document.getElementById('recetaModalidad').value;
        const select = document.getElementById(modalidad === 'Tipo' ? 'recetaTipo' : 'recetaInsumo');
        const unidad = document.getElementById('recetaUnidad').value;
        const doseInput = document.getElementById('recetaDosis');
        const dose = Number(doseInput?.value);
        if (!select?.value || !unidad || !Number.isFinite(dose) || !(dose > 0)) {
            showTableMessage('error', 'Seleccione producto o tipo, unidad compatible y dosis mayor a cero.');
            return false;
        }
        const option = select.options[select.selectedIndex];
        const esUnidadEntera = option?.dataset?.categoria === 'Unidades' || ['unidad', 'unidades', 'u'].includes((unidad || '').trim().toLowerCase());
        if (esUnidadEntera && !Number.isInteger(dose)) {
            showTableMessage('error', 'Los insumos medidos en unidades no permiten cantidades decimales.');
            return false;
        }
        let tiposHerramienta = [];
        try { tiposHerramienta = JSON.parse(document.getElementById('tipos-herramienta-json')?.value || '[]'); } catch { }
        if (modalidad === 'Tipo' && (tiposHerramienta.includes(select.value) || [...select.options].some(o => o.value === select.value && o.dataset.protegido === 'true'))) {
            showTableMessage('error', 'Seleccione una herramienta específica, no el tipo Herramienta.');
            return false;
        }
        const item = { Modalidad: modalidad, InsumoId: modalidad === 'Producto' ? select.value : '', TipoId: modalidad === 'Tipo' ? select.value : '', NombreInsumo: modalidad === 'Producto' ? option.dataset.nombre : '', NombreTipo: modalidad === 'Tipo' ? option.dataset.nombre : '', Categoria: option.dataset.categoria || '', UnidadMedida: unidad, DosisTeorica: dose };
        const items = recetaEditorTarget.Receta || [];
        const index = items.findIndex(x => modalidad === 'Tipo' ? x.Modalidad === 'Tipo' && x.TipoId === select.value : x.InsumoId === select.value);
        if (index >= 0) items[index] = item; else items.push(item);
        recetaEditorTarget.Receta = items;
        select.value = '';
        const recetaInsumoSearch = document.getElementById('recetaInsumoSearch');
        if (recetaInsumoSearch) recetaInsumoSearch.value = '';
        document.getElementById('recetaInsumoDropdown')?.classList?.add('hidden');
        doseInput.value = '';
        actualizarUnidadesReceta();
        renderRecipeEditor();
        syncRecipeAvailableOptions();
        return true;
    }

    window.addRecipeItem = addRecipeItem;

    window.removeRecipeItem = function (index) {
        recetaEditorTarget.Receta.splice(index, 1);
        renderRecipeEditor();
        syncRecipeAvailableOptions();
    };

    function renderRecipeEditor() {
        const container = document.getElementById('receta-editor-list');
        if (!container) return;
        container.innerHTML = (recetaEditorTarget?.Receta || []).map((item, index) =>
            `<div class="flex justify-between items-center rounded border p-2 dark:border-gray-600 dark:text-white">
                <span>${escapeHtml(item.NombreTipo || item.NombreInsumo || item.TipoId || item.InsumoId)} - ${item.DosisTeorica} ${escapeHtml(unidadRecetaVisible(item.UnidadMedida))}</span>
                <button type="button" onclick="removeRecipeItem(${index})" class="inline-flex items-center gap-1 text-red-600 hover:text-red-700"><svg aria-hidden="true" class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24"><path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"/></svg>Quitar</button>
            </div>`).join('') || '<p class="text-sm text-gray-500">No hay insumos configurados.</p>';
    }

    function renderServicioRecipeList() {
        const container = document.getElementById('servicio-receta-list');
        if (!container) return;
        let receta = [];
        try { receta = JSON.parse(document.getElementById('RecetaJson')?.value || '[]'); } catch { }
        container.innerHTML = receta.map(x =>
            `<div class="text-sm text-gray-700 dark:text-gray-300">${escapeHtml(x.NombreTipo || x.NombreInsumo || x.TipoId || x.InsumoId)}: ${x.DosisTeorica} ${escapeHtml(unidadRecetaVisible(x.UnidadMedida))}</div>`).join('') ||
            '<p class="text-sm text-gray-500">No hay insumos configurados.</p>';
    }

    // Guarda cambios y cierra
    window.saveEtapasModal = function () {
        let receta = [];
        try { receta = JSON.parse(document.getElementById('RecetaJson')?.value || '[]'); } catch { showTableMessage('error', 'Receta inválida.'); return; }
        if (etapasEnMemoria.length && receta.length && !originalEtapasSnapshot.length) {
            showTableMessage('error', 'Quite la receta del servicio antes de agregar etapas.');
            return;
        }
        // Guardar etapas en el input hidden
        const etapasJson = JSON.stringify(etapasEnMemoria);
        const hiddenInput = document.getElementById('etapas-json');
        if (hiddenInput) {
            hiddenInput.value = etapasJson;
        }
        actualizarVisibilidadReceta();

        // Actualizar contador
        const countSpan = document.getElementById('etapas-count');
        if (countSpan) {
            countSpan.textContent = etapasEnMemoria.length;
        }

        // Cerrar modal usando Flowbite (remueve backdrop y restaura scroll)
        cerrarModal('etapasModal');

        // Limpiar input
        const inputNombre = document.getElementById('nuevaEtapaNombre');
        if (inputNombre) {
            inputNombre.value = '';
        }
    };

    // Cancela y descarta cambios
    window.cancelEtapasModal = function () {
        // Restaurar desde el snapshot
        try {
            etapasEnMemoria = JSON.parse(JSON.stringify(originalEtapasSnapshot));
        } catch {
            etapasEnMemoria = Array.isArray(originalEtapasSnapshot) ? [...originalEtapasSnapshot] : [];
        }

        // NO escribir el hidden ni actualizar contador (se mantienen valores previos)
        cerrarModal('etapasModal');

        // Limpiar input
        const inputNombre = document.getElementById('nuevaEtapaNombre');
        if (inputNombre) {
            inputNombre.value = '';
        }
    };

    /**
     * Renderiza la lista de etapas en el modal
     */
    function renderEtapasList() {
        const container = document.getElementById('etapas-list');
        if (!container) return;

        if (etapasEnMemoria.length === 0) {
            container.innerHTML = `
                <div class="text-center text-gray-500 dark:text-gray-400 py-8">
                    No hay etapas agregadas. Agregue una etapa usando el campo de arriba.
                </div>
            `;
            return;
        }

        container.innerHTML = etapasEnMemoria.map((etapa, index) => `
            <div class="flex items-center justify-between p-3 bg-gray-50 dark:bg-gray-700 rounded-lg border border-gray-200 dark:border-gray-600">
                <div class="flex items-center gap-3">
                    <span class="text-sm font-medium text-gray-700 dark:text-gray-300">${index + 1}.</span>
                    <span class="text-sm text-gray-900 dark:text-white">${escapeHtml(etapa.Nombre)}</span>
                </div>
                <button type="button" onclick="editarRecetaEtapa('${etapa.Id}')"
                        class="inline-flex items-center gap-1 text-blue-600 hover:text-blue-700 mr-3">
                    <svg aria-hidden="true" class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24"><path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 4v16m8-8H4"/></svg> Receta
                </button>
                <button type="button" onclick="eliminarEtapa('${etapa.Id}')" aria-label="Eliminar etapa ${escapeHtml(etapa.Nombre)}"
                        class="text-red-600 hover:text-red-700 dark:text-red-400 dark:hover:text-red-300">
                    <svg aria-hidden="true" class="w-5 h-5" fill="none" stroke="currentColor" stroke-width="2" viewBox="0 0 24 24">
                        <path stroke-linecap="round" stroke-linejoin="round" d="M6 18L18 6M6 6l12 12"></path>
                    </svg>
                </button>
            </div>
        `).join('');
    }

    /**
     * Escapa HTML para prevenir XSS
     */
    function escapeHtml(text) {
        const div = document.createElement('div');
        div.textContent = text;
        return div.innerHTML;
    }

    /**
     * Maneja la tecla Enter en el input de nueva etapa
     */
    function handleEtapaInputKeyPress(event) {
        if (event.key === 'Enter') {
            event.preventDefault();
            agregarEtapa();
        }
    }

    // =====================================
    // FILTROS (SUBMIT AJAX)
    // =====================================
    /**
     * Intercepta el submit de filtros para aplicar y recargar tabla.
     */
    function setupFilterFormSubmit() {
        const form = document.getElementById('filterForm');
        if (!form || form.dataset.submitSetup === 'true') return;

        form.addEventListener('submit', function (e) {
            e.preventDefault();
            e.stopPropagation();
            
            // Validar campos de precio antes de enviar
            const precioDesde = document.getElementById('precioDesde');
            const precioHasta = document.getElementById('precioHasta');
            
            let isValid = true;
            
            // Validar precioDesde
            if (precioDesde && precioDesde.value.trim() !== '') {
                const value = parseFloat(precioDesde.value);
                const min = precioDesde.hasAttribute('min') ? parseFloat(precioDesde.getAttribute('min')) : 0;
                const max = precioDesde.hasAttribute('max') ? parseFloat(precioDesde.getAttribute('max')) : null;
                
                if (isNaN(value) || value < 0) {
                    precioDesde.setCustomValidity('Ingrese un precio válido');
                    isValid = false;
                } else if (value < min) {
                    precioDesde.setCustomValidity(`El valor debe ser mayor de o igual a ${min.toFixed(2)}`);
                    isValid = false;
                } else if (max !== null && value > max) {
                    precioDesde.setCustomValidity(`El valor debe ser menor de o igual a ${max.toFixed(2)}`);
                    isValid = false;
                } else {
                    precioDesde.setCustomValidity('');
                }
            } else if (precioDesde) {
                precioDesde.setCustomValidity('');
            }
            
            // Validar precioHasta
            if (precioHasta && precioHasta.value.trim() !== '') {
                const value = parseFloat(precioHasta.value);
                const min = precioHasta.hasAttribute('min') ? parseFloat(precioHasta.getAttribute('min')) : 0;
                const max = precioHasta.hasAttribute('max') ? parseFloat(precioHasta.getAttribute('max')) : null;
                
                if (isNaN(value) || value < 0) {
                    precioHasta.setCustomValidity('Ingrese un precio válido');
                    isValid = false;
                } else if (value < min) {
                    precioHasta.setCustomValidity(`El valor debe ser mayor de o igual a ${min.toFixed(2)}`);
                    isValid = false;
                } else if (max !== null && value > max) {
                    precioHasta.setCustomValidity(`El valor debe ser menor de o igual a ${max.toFixed(2)}`);
                    isValid = false;
                } else {
                    precioHasta.setCustomValidity('');
                }
            } else if (precioHasta) {
                precioHasta.setCustomValidity('');
            }
            
            // Validar que precioDesde <= precioHasta
            if (precioDesde && precioHasta && 
                precioDesde.value.trim() !== '' && precioHasta.value.trim() !== '') {
                const desde = parseFloat(precioDesde.value);
                const hasta = parseFloat(precioHasta.value);
                
                if (!isNaN(desde) && !isNaN(hasta) && desde > hasta) {
                    precioDesde.setCustomValidity('El precio mínimo no puede ser mayor que el precio máximo');
                    isValid = false;
                }
            }
            
            // Usar checkValidity() para validar el formulario completo
            if (!form.checkValidity() || !isValid) {
                form.reportValidity();
                return false;
            }

            // Reiniciar paginación
            const pg = form.querySelector('input[name="pageNumber"]');
            if (pg) pg.value = '1';

            // Persistir término de búsqueda currentSearchTerm (si hay)
            const searchInput = document.getElementById('simple-search');
            if (searchInput) currentSearchTerm = searchInput.value.trim();

            // Cerrar dropdown de filtros si está abierto
            const dd = document.getElementById('filterDropdown');
            if (dd) dd.classList.add('hidden');

            // Recargar tabla con nuevos filtros
            reloadServicioTable(1, { silent: false });

            // Limpiar query string para evitar acumulación de parámetros
            if (history.replaceState) history.replaceState(null, '', window.location.pathname);

            // Mensaje informativo
            if (typeof schedulePriceHintsRefresh === 'function') {
                schedulePriceHintsRefresh();
            }
        });

        form.dataset.submitSetup = 'true';
    }

    /**
 * Configura la validación del campo de formato de patente en tiempo real
 */
    function setupFormatoPatenteValidation() {
        const formatoInput = document.getElementById('formatoPatenteServicio');

        if (!formatoInput) return;

        formatoInput.addEventListener('input', function (e) {
            const valor = this.value;
            const cursorPos = this.selectionStart;

            // Filtrar solo caracteres válidos: n, l, ., -, |
            const valorFiltrado = valor
                .split('')
                .filter(char => /[nNlL.\-|]/.test(char))
                .join('')
                .toLowerCase(); // Convertir a minúsculas

            if (valor !== valorFiltrado) {
                this.value = valorFiltrado;
                // Ajustar posición del cursor
                const diff = valor.length - valorFiltrado.length;
                this.setSelectionRange(cursorPos - diff, cursorPos - diff);
            }

            // ✅ NUEVA: Validación adicional en tiempo real
            const tieneCaracteresValidos = /[nl]/.test(this.value);
            if (this.value.length > 0 && !tieneCaracteresValidos) {
                this.setCustomValidity('Debe contener al menos una "n" o "l"');
            } else if (this.value.length > 0 && this.value.length < 3) {
                this.setCustomValidity('El formato debe tener al menos 3 caracteres');
            } else {
                this.setCustomValidity('');
            }
        });

        formatoInput.addEventListener('blur', function () {
            const valor = this.value.trim();

            if (valor.length > 0 && valor.length < 3) {
                this.setCustomValidity('El formato debe tener al menos 3 caracteres');
                this.reportValidity();
            } else if (valor.length > 0 && !/[nl]/.test(valor)) {
                this.setCustomValidity('Debe contener al menos una "n" o "l"');
                this.reportValidity();
            } else {
                this.setCustomValidity('');
            }
        });
    }

    // =====================================
    // TOOLTIPS Y VALIDACIÓN DINÁMICA PARA FILTROS
    // =====================================
    function initFilterTooltips() {
        // Tooltips y validación para campos de precio
        const precioDesde = document.getElementById('precioDesde');
        const precioHasta = document.getElementById('precioHasta');

        if (precioDesde) {
            // Prevenir entrada de caracteres no numéricos (excepto punto decimal)
            precioDesde.addEventListener('keypress', function(e) {
                const char = String.fromCharCode(e.which);
                if (!/[\d.]/.test(char)) {
                    e.preventDefault();
                }
                // Solo permitir un punto decimal
                if (char === '.' && this.value.includes('.')) {
                    e.preventDefault();
                }
            });
        }

        if (precioHasta) {
            // Prevenir entrada de caracteres no numéricos (excepto punto decimal)
            precioHasta.addEventListener('keypress', function(e) {
                const char = String.fromCharCode(e.which);
                if (!/[\d.]/.test(char)) {
                    e.preventDefault();
                }
                // Solo permitir un punto decimal
                if (char === '.' && this.value.includes('.')) {
                    e.preventDefault();
                }
            });
        }
    }

    // Nota: initFilterTooltips() se llama desde initializeServiciosPage()

})();
