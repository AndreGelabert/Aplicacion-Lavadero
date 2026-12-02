/**
 * ================================================
 * VEHICULO.JS - FUNCIONALIDAD DE LA PÁGINA DE VEHÍCULOS
 * ================================================
 * Responsabilidades:
 *  - Búsqueda con debounce y ordenamiento de tabla
 *  - Filtros y recarga parcial (tabla)
 *  - Formulario AJAX solo para edición
 *  - Gestión de activación/desactivación (modal de confirmación)
 *  - Notificaciones de operaciones
 *  - Validación dinámica de patente según tipo de vehículo
 */

(function () {
    'use strict';

    const escapeHtml = text => window.SiteModule?.escapeHtmlText
        ? window.SiteModule.escapeHtmlText(text)
        : (() => {
            if (!text) return '';
            const div = document.createElement('div');
            div.textContent = text;
            return div.innerHTML;
        })();

    // ===================== Estado interno =====================
    let currentPage = 1;
    let currentSearchTerm = "";
    let currentSortBy = "Patente";
    let currentSortOrder = "asc";
    let searchTimeout;
    let tableSequence = 0;
    let vehiculoMsgTimeout = null;
    let tableMsgTimeout = null;
    
    // Listas para filtros dinámicos
    let marcasDisponibles = [];
    let coloresDisponibles = [];
    let marcasSeleccionadas = [];
    let coloresSeleccionados = [];
    
    // Cache de formatos de tipos de vehículo para validación de patente
    let tiposVehiculoFormatos = {};

    function appendFormDataToParams(params, form) {
        if (window.SiteModule?.appendFormDataToParams) {
            return window.SiteModule.appendFormDataToParams(params, form);
        }
        for (const [key, value] of new FormData(form).entries()) params.append(key, value);
        return params;
    }

    // ===================== Inicialización del módulo =====================
    window.PageModules = window.PageModules || {};
    window.PageModules.vehiculos = { init: initializeVehiculosPage };

    document.addEventListener("DOMContentLoaded", () => {
        try { window.PageModules?.vehiculos?.init(); }
        catch { initializeVehiculosPage(); }
    });

    /**
     * Inicializa el comportamiento principal de la página de Vehículos
     */
    function initializeVehiculosPage() {
        setupInitialState();
        setupSearchWithDebounce();
        setupFilterFormSubmit();
        setupDynamicFilters();
        setupModals();
        setupPatenteValidation(); // Nueva funcionalidad de validación de patente
        checkEditMode();
        // Solo llamar una vez al inicio, no después de cada recarga
        // window.CommonUtils?.setupDefaultFilterForm();
    }

    // ===================== Validación dinámica de patente =====================

    /**
     * Valida la patente según el formato del tipo de vehículo seleccionado.
     * @returns {boolean} true si es válida, false si no
     */
    function validatePatente() {
        const tipoVehiculoSelect = document.getElementById('TipoVehiculo');
        const patenteInput = document.getElementById('Patente');
        const errorSpan = document.getElementById('patente-validation-error');

        if (!tipoVehiculoSelect || !patenteInput) return true;

        const tipoVehiculo = tipoVehiculoSelect.value;
        const patente = patenteInput.value.trim().toUpperCase();

        // Limpiar error previo
        if (errorSpan) {
            errorSpan.classList.add('hidden');
            errorSpan.textContent = '';
        }
        patenteInput.classList.remove('border-red-500');

        // Si no hay tipo seleccionado, no validar
        if (!tipoVehiculo) {
            patenteInput.setCustomValidity('Debe seleccionar un tipo de vehículo primero');
            return false;
        }

        // Si la patente está vacía, no validar aún
        if (!patente || patente.length === 0) {
            patenteInput.setCustomValidity('');
            return true;
        }

        const tipoInfo = tiposVehiculoFormatos[tipoVehiculo];

        // Si no hay formato definido, aceptar cualquier alfanumérico de al menos 3 caracteres
        if (!tipoInfo || !tipoInfo.regex) {
            if (patente.length < 3) {
                patenteInput.setCustomValidity('La patente debe tener al menos 3 caracteres');
                if (errorSpan) {
                    errorSpan.textContent = 'La patente debe tener al menos 3 caracteres';
                    errorSpan.classList.remove('hidden');
                }
                patenteInput.classList.add('border-red-500');
                return false;
            }
            patenteInput.setCustomValidity('');
            return true;
        }

        // ✅ CRÍTICO: Validar contra el regex estrictamente
        try {
            const regex = new RegExp(tipoInfo.regex);
            if (!regex.test(patente)) {
                const formatoLegible = tipoInfo.formatoPatente
                    .replace(/l/g, 'L')
                    .replace(/n/g, 'N')
                    .replace(/\|/g, ' o ');

                const mensajeError = `El formato debe ser: ${formatoLegible} (L=letra, N=número)`;

                patenteInput.setCustomValidity(mensajeError);
                if (errorSpan) {
                    errorSpan.textContent = mensajeError;
                    errorSpan.classList.remove('hidden');
                }
                patenteInput.classList.add('border-red-500');
                return false;
            }
        } catch (e) {
            console.error('Error en regex de tipo de vehículo:', e);
        }

        patenteInput.setCustomValidity('');
        if (errorSpan) {
            errorSpan.classList.add('hidden');
            errorSpan.textContent = '';
        }
        patenteInput.classList.remove('border-red-500');
        return true;
    }

    /**
     * Valida que el caracter ingresado sea válido según el formato esperado
     * @param {string} formato - Formato de la patente (ej: "lllnnn")
     * @param {string} valor - Valor actual del input
     * @param {string} caracter - Caracter que se está intentando ingresar
     * @returns {boolean} true si el caracter es válido, false si no
     */
    function esCaracterValido(formato, valor, caracter) {
        // Permitir siempre el borrado
        if (caracter === '') return true;
        
        // Obtener la posición actual (sin contar separadores como puntos o guiones)
        const posicionSinSeparadores = valor.replace(/[.\-\s]/g, '').length;
        
        // Obtener los formatos posibles (separados por |)
        const formatosPosibles = formato.split('|');
        
        for (const fmt of formatosPosibles) {
            // Remover separadores del formato para obtener solo las posiciones de caracteres
            const formatoLimpio = fmt.replace(/[.\-\s]/g, '');
            
            if (posicionSinSeparadores < formatoLimpio.length) {
                const caracterEsperado = formatoLimpio[posicionSinSeparadores];
                
                if (caracterEsperado === 'l' || caracterEsperado === 'L') {
                    // Se espera una letra
                    if (/[A-Za-z]/.test(caracter)) return true;
                } else if (caracterEsperado === 'n' || caracterEsperado === 'N') {
                    // Se espera un número
                    if (/[0-9]/.test(caracter)) return true;
                }
            }
        }
        
        // Permitir separadores comunes
        if (/[.\-\s]/.test(caracter)) return true;
        
        return false;
    }

    /**
     * Configura la validación dinámica de la patente basada en el tipo de vehículo seleccionado.
     */
    async function setupPatenteValidation() {
        // Cargar formatos de tipos de vehículo
        await loadTiposVehiculoFormatos();

        // Agregar listener al cambio de tipo de vehículo
        const tipoVehiculoSelect = document.getElementById('TipoVehiculo');
        if (tipoVehiculoSelect) {
            tipoVehiculoSelect.addEventListener('change', function() {
                updatePatenteFormatoHint(this.value);
                validatePatente();
            });
            
            // Inicializar con el valor actual
            if (tipoVehiculoSelect.value) {
                updatePatenteFormatoHint(tipoVehiculoSelect.value);
            }
        }

        // Agregar validación en tiempo real al campo de patente
        const patenteInput = document.getElementById('Patente');
        if (patenteInput) {
            let lastValidValue = patenteInput.value;
            
            patenteInput.addEventListener('input', function (e) {
                const tipoVehiculo = tipoVehiculoSelect?.value;
                const tipoInfo = tiposVehiculoFormatos[tipoVehiculo];
                
                // Convertir a mayúsculas
                const start = this.selectionStart;
                const end = this.selectionEnd;
                const valorAnterior = lastValidValue;
                let valorActual = this.value.toUpperCase();
                
                // Si hay un formato definido, validar caracter por caracter
                if (tipoInfo && tipoInfo.formatoPatente) {
                    const formato = tipoInfo.formatoPatente;
                    
                    // Si se está ingresando texto (no borrando)
                    if (valorActual.length > valorAnterior.length) {
                        const ultimoCaracter = valorActual[valorActual.length - 1];
                        const valorSinUltimo = valorActual.slice(0, -1);
                        
                        // Validar si el caracter es válido
                        if (!esCaracterValido(formato, valorSinUltimo, ultimoCaracter)) {
                            // Rechazar el caracter, restaurar valor anterior
                            this.value = valorAnterior;
                            this.setSelectionRange(start - 1, end - 1);
                            return;
                        }
                    }
                }
                
                this.value = valorActual;
                this.setSelectionRange(start, end);
                lastValidValue = valorActual;
                validatePatente();
            });
            
            patenteInput.addEventListener('blur', function () {
                validatePatente();
            });
            
            patenteInput.addEventListener('paste', function (e) {
                e.preventDefault();
                const pastedText = (e.clipboardData || window.clipboardData).getData('text').toUpperCase();
                
                // Permitir pegar y luego validar
                const start = this.selectionStart;
                const end = this.selectionEnd;
                const valorActual = this.value;
                const nuevoValor = valorActual.substring(0, start) + pastedText + valorActual.substring(end);
                
                this.value = nuevoValor;
                this.setSelectionRange(start + pastedText.length, start + pastedText.length);
                
                // Validar después de pegar
                setTimeout(() => validatePatente(), 0);
            });
        }
    }

    /**
     * Carga los formatos de todos los tipos de vehículo desde el servidor.
     */
    async function loadTiposVehiculoFormatos() {
        try {
            const response = await window.Peticiones.enviar('/Servicio/ObtenerTiposConFormatos');
            const tipos = await response.json();
            
            tiposVehiculoFormatos = {};
            tipos.forEach(t => {
                tiposVehiculoFormatos[t.nombre] = {
                    formatoPatente: t.formatoPatente,
                    regex: t.regex
                };
            });
        } catch (error) {
            console.error('Error al cargar formatos de tipos de vehículo:', error);
        }
    }

    /**
     * Actualiza el mensaje de ayuda del formato de la patente.
     */
    function updatePatenteFormatoHint(tipoVehiculo) {
        const hintElement = document.getElementById('patente-formato-hint');
        const patenteInput = document.getElementById('Patente');
        
        if (!hintElement) return;
        
        if (!tipoVehiculo) {
            hintElement.textContent = 'Seleccione un tipo de vehículo';
            if (patenteInput) {
                patenteInput.placeholder = 'Seleccione tipo de vehículo primero';
            }
            return;
        }

        const tipoInfo = tiposVehiculoFormatos[tipoVehiculo];
        
        if (tipoInfo && tipoInfo.formatoPatente) {
            // Mostrar formato legible
            const formatoLegible = tipoInfo.formatoPatente
                .replace(/l/g, 'L')
                .replace(/n/g, 'N')
                .replace(/\|/g, ' o ');
            hintElement.innerHTML = `Formato: <code class="bg-gray-100 dark:bg-gray-600 px-1 rounded">${formatoLegible}</code> (L=letra, N=número)`;
            if (patenteInput) {
                patenteInput.placeholder = formatoLegible.split(' o ')[0]; // Mostrar el primer formato como placeholder
            }
        } else {
            hintElement.textContent = 'Ingrese la patente del vehículo';
            if (patenteInput) {
                patenteInput.placeholder = 'Ej: AA123BB';
            }
        }
    }
    
    // Exponer función para uso externo (ej: desde cliente.js)
    window.validatePatente = validatePatente;
    window.loadTiposVehiculoFormatos = loadTiposVehiculoFormatos;
    window.updatePatenteFormatoHint = updatePatenteFormatoHint;

    // ===================== Configuración inicial =====================

    function setupInitialState() {
        const pageInput = document.getElementById("current-page-value");
        if (pageInput) currentPage = parseInt(pageInput.value);

        const sortInput = document.getElementById("current-sort-by");
        if (sortInput) currentSortBy = sortInput.value;

        const orderInput = document.getElementById("current-sort-order");
        if (orderInput) currentSortOrder = orderInput.value;
    }

    function checkEditMode() {
        const formTitle = document.getElementById('form-title');
        const accordion = document.getElementById('accordion-flush');
        
        // Solo mostrar el acordeón si realmente estamos en modo edición (viene de la URL)
        if (formTitle && formTitle.textContent.includes('Editando') && accordion && !accordion.classList.contains('hidden')) {
            const accordionBody = document.getElementById('accordion-flush-body-1');
            const accordionBtn = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
            
            if (accordionBody && accordionBtn) {
                // Abrir el acordeón automáticamente solo si el acordeón está visible
                if (accordionBody.classList.contains('hidden')) {
                    accordionBtn.click();
                }
            }
        }
    }

    // ===================== Búsqueda (debounce) =====================

    function setupSearchWithDebounce() {
        const searchInput = document.getElementById("simple-search");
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
                    reloadVehiculoTable(1, { silent: true });
                    return;
                }
                performServerSearch(searchTerm, { silent: true });
            }, 500);
        });
    }

    // ===================== Ordenamiento tabla =====================

    window.sortTable = function (column) {
        if (currentSortBy === column) {
            currentSortOrder = currentSortOrder === "asc" ? "desc" : "asc";
        } else {
            currentSortBy = column;
            currentSortOrder = "asc";
        }
        reloadVehiculoTable();
    };

    // ===================== Filtros y recarga de tabla =====================

    function buildFilterParams() {
        const form = document.getElementById('filterForm');
        const params = new URLSearchParams();
        if (!form) return params;

        const fd = new FormData(form);
        for (const [k, v] of fd.entries()) {
            params.append(k, v);
        }
        return params;
    }

    function reloadVehiculoTable(page, filterOptions = { silent: true }) {
        if (!document.getElementById('vehiculo-table-container')) return;
        if (page) currentPage = page;

        const params = buildFilterParams();
        params.set('searchTerm', currentSearchTerm);
        params.set('pageNumber', currentPage.toString());
        params.set('sortBy', currentSortBy);
        params.set('sortOrder', currentSortOrder);

        const url = `/Vehiculo/TablePartial?${params.toString()}`;

        return applyVehiculoTable(url, { headers: { 'Cache-Control': 'no-cache' }, cache: 'no-store' }, filterOptions);
    }

    function applyVehiculoTable(url, options, filterOptions = { silent: true }) {
        const sequence = ++tableSequence;
        return Peticiones.filtrar('vehiculo', async () => {
            const html = await Peticiones.texto(url, options);
            if (sequence !== tableSequence) throw new DOMException('Obsolete', 'AbortError');
            const container = document.getElementById('vehiculo-table-container');
            container.innerHTML = html;
            const cp = document.getElementById('current-page-value')?.value;
            if (cp) container.dataset.currentPage = cp;
        }, filterOptions);
    }

    window.reloadVehiculoTable = reloadVehiculoTable;

    window.getCurrentTablePage = function () {
        return parseInt(document.getElementById('vehiculo-table-container')?.dataset.currentPage || '1');
    };

    function setupFilterFormSubmit() {
        const form = document.getElementById('filterForm');
        if (!form || form.dataset.submitSetup === 'true') return;

        form.addEventListener('submit', (e) => {
            e.preventDefault();
            e.stopPropagation();

            // Agregar inputs hidden para marcas y colores seleccionados
            // Primero eliminar los anteriores
            form.querySelectorAll('input[name="marcas"]').forEach(inp => inp.remove());
            form.querySelectorAll('input[name="colores"]').forEach(inp => inp.remove());

            // Agregar los nuevos
            marcasSeleccionadas.forEach(marca => {
                const input = document.createElement('input');
                input.type = 'hidden';
                input.name = 'marcas';
                input.value = marca;
                form.appendChild(input);
            });

            coloresSeleccionados.forEach(color => {
                const input = document.createElement('input');
                input.type = 'hidden';
                input.name = 'colores';
                input.value = color;
                form.appendChild(input);
            });

            const pg = form.querySelector('input[name="pageNumber"]');
            if (pg) pg.value = '1';

            const searchInput = document.getElementById('simple-search');
            if (searchInput) currentSearchTerm = searchInput.value.trim();

            // Cerrar el dropdown usando el botón de toggle
            const filterButton = document.getElementById('filterDropdownButton');
            if (filterButton) {
                filterButton.click();
            }

            reloadVehiculoTable(1, { silent: false });

            if (history.replaceState) history.replaceState(null, '', window.location.pathname);


        });

        form.dataset.submitSetup = 'true';
    }

    function setupDynamicFilters() {
        // Setup búsqueda de marcas con dropdown
        const marcaSearch = document.getElementById('marca-filter-search');
        const marcaDropdown = document.getElementById('marca-filter-list');
        
        if (marcaSearch && marcaDropdown) {
            marcaSearch.addEventListener('input', function() {
                const value = this.value.trim();
                if (value.length > 0) {
                    filterMarcaList(value);
                    marcaDropdown.classList.remove('hidden');
                } else {
                    marcaDropdown.classList.add('hidden');
                }
            });
            
            marcaSearch.addEventListener('focus', function() {
                if (this.value.trim().length > 0) {
                    marcaDropdown.classList.remove('hidden');
                }
            });
        }

        // Setup búsqueda de colores con dropdown
        const colorSearch = document.getElementById('color-filter-search');
        const colorDropdown = document.getElementById('color-filter-list');
        
        if (colorSearch && colorDropdown) {
            colorSearch.addEventListener('input', function() {
                const value = this.value.trim();
                if (value.length > 0) {
                    filterColorList(value);
                    colorDropdown.classList.remove('hidden');
                } else {
                    colorDropdown.classList.add('hidden');
                }
            });
            
            colorSearch.addEventListener('focus', function() {
                if (this.value.trim().length > 0) {
                    colorDropdown.classList.remove('hidden');
                }
            });
        }
        
        // Cerrar dropdowns al hacer click fuera
        document.addEventListener('click', function(e) {
            if (marcaSearch && marcaDropdown && 
                !marcaSearch.contains(e.target) && 
                !marcaDropdown.contains(e.target)) {
                marcaDropdown.classList.add('hidden');
            }
            
            if (colorSearch && colorDropdown && 
                !colorSearch.contains(e.target) && 
                !colorDropdown.contains(e.target)) {
                colorDropdown.classList.add('hidden');
            }
        });

        // Delegated handlers for filter lists and selected chip containers
        if (marcaDropdown && !marcaDropdown.dataset.bound) {
            marcaDropdown.addEventListener('click', function(e) {
                const item = e.target.closest('[data-add-marca]');
                if (!item) return;
                e.stopPropagation();
                window.agregarMarcaSeleccionada(item.dataset.addMarca);
            });
            marcaDropdown.dataset.bound = 'true';
        }
        if (colorDropdown && !colorDropdown.dataset.bound) {
            colorDropdown.addEventListener('click', function(e) {
                const item = e.target.closest('[data-add-color]');
                if (!item) return;
                e.stopPropagation();
                window.agregarColorSeleccionado(item.dataset.addColor);
            });
            colorDropdown.dataset.bound = 'true';
        }
        const marcasSelContainer = document.getElementById('marcas-seleccionadas-container');
        if (marcasSelContainer && !marcasSelContainer.dataset.bound) {
            marcasSelContainer.addEventListener('click', function(e) {
                const removeBtn = e.target.closest('[data-remove-marca]');
                if (removeBtn) {
                    e.stopPropagation();
                    window.removerMarcaSeleccionada(removeBtn.dataset.removeMarca);
                    return;
                }
                if (e.target.closest('[data-remove-all-marcas]')) {
                    e.stopPropagation();
                    window.removerTodasLasMarcasSeleccionadas();
                }
            });
            marcasSelContainer.dataset.bound = 'true';
        }
        const coloresSelContainer = document.getElementById('colores-seleccionados-container');
        if (coloresSelContainer && !coloresSelContainer.dataset.bound) {
            coloresSelContainer.addEventListener('click', function(e) {
                const removeBtn = e.target.closest('[data-remove-color]');
                if (removeBtn) {
                    e.stopPropagation();
                    window.removerColorSeleccionado(removeBtn.dataset.removeColor);
                    return;
                }
                if (e.target.closest('[data-remove-all-colores]')) {
                    e.stopPropagation();
                    window.removerTodosLosColoresSeleccionados();
                }
            });
            coloresSelContainer.dataset.bound = 'true';
        }

        // Cargar listas iniciales
        loadMarcasYColores();
    }

    async function loadMarcasYColores() {
        try {
            const marcasElement = document.getElementById('marca-filter-list');
            const coloresElement = document.getElementById('color-filter-list');

            if (!marcasElement || !coloresElement) return;

            const response = await window.Peticiones.enviar('/Vehiculo/GetMarcasYColores');
            const data = await response.json();
            
            marcasDisponibles = data.marcas || [];
            coloresDisponibles = data.colores || [];

            if (marcasSeleccionadas.length > 0) {
                const validMarcas = new Set(marcasDisponibles);
                const filtered = marcasSeleccionadas.filter(m => validMarcas.has(m));
                if (filtered.length !== marcasSeleccionadas.length) {
                    marcasSeleccionadas = filtered;
                    updateMarcasSeleccionadasUI();
                    const filterForm = document.getElementById('filterForm');
                    if (filterForm) {
                        filterForm.querySelectorAll('input[name="marcas"]').forEach(inp => inp.remove());
                        marcasSeleccionadas.forEach(m => {
                            const inp = document.createElement('input');
                            inp.type = 'hidden';
                            inp.name = 'marcas';
                            inp.value = m;
                            filterForm.appendChild(inp);
                        });
                    }
                }
            }

            renderMarcasList(document.getElementById('marca-filter-search')?.value || '');
            renderColoresList(document.getElementById('color-filter-search')?.value || '');
        } catch (error) {
            console.error('Error cargando marcas y colores:', error);
        }
    }

    function escapeAttr(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');
    }

    function renderMarcasList(filterText = '') {
        const container = document.getElementById('marca-filter-list');
        if (!container) return;

        let marcas = marcasDisponibles;
        if (filterText) {
            const lower = filterText.toLowerCase();
            marcas = marcas.filter(m => m.toLowerCase().includes(lower));
        }

        // Filtrar las que ya están seleccionadas
        marcas = marcas.filter(m => !marcasSeleccionadas.includes(m));

        container.innerHTML = marcas.map(marca => `
            <div class="px-3 py-2 cursor-pointer hover:bg-blue-100 dark:hover:bg-blue-900 text-sm text-gray-900 dark:text-white truncate"
                 data-add-marca="${escapeAttr(marca)}">
                ${escapeHtml(marca)}
            </div>
        `).join('');

        if (marcas.length === 0) {
            container.innerHTML = '<div class="p-2 text-sm text-gray-500 dark:text-gray-400">No hay más marcas disponibles</div>';
        }
    }

    function renderColoresList(filterText = '') {
        const container = document.getElementById('color-filter-list');
        if (!container) return;

        let colores = coloresDisponibles;
        if (filterText) {
            const lower = filterText.toLowerCase();
            colores = colores.filter(c => c.toLowerCase().includes(lower));
        }

        // Filtrar los que ya están seleccionados
        colores = colores.filter(c => !coloresSeleccionados.includes(c));

        container.innerHTML = colores.map(color => `
            <div class="px-3 py-2 cursor-pointer hover:bg-blue-100 dark:hover:bg-blue-900 text-sm text-gray-900 dark:text-white truncate"
                 data-add-color="${escapeAttr(color)}">
                ${escapeHtml(color)}
            </div>
        `).join('');

        if (colores.length === 0) {
            container.innerHTML = '<div class="p-2 text-sm text-gray-500 dark:text-gray-400">No hay más colores disponibles</div>';
        }
    }

    function filterMarcaList(searchText) {
        renderMarcasList(searchText);
    }

    function filterColorList(searchText) {
        renderColoresList(searchText);
    }

    /**
     * Agrega una marca a la lista de seleccionadas
     */
    window.agregarMarcaSeleccionada = function(marca) {
        if (!marcasSeleccionadas.includes(marca)) {
            marcasSeleccionadas.push(marca);
            updateMarcasSeleccionadasUI();
            
            // Limpiar input y ocultar dropdown
            const marcaSearch = document.getElementById('marca-filter-search');
            const marcaDropdown = document.getElementById('marca-filter-list');
            if (marcaSearch) marcaSearch.value = '';
            if (marcaDropdown) marcaDropdown.classList.add('hidden');
            
            renderMarcasList('');
        }
    };

    /**
     * Remueve una marca de la lista de seleccionadas
     */
    window.removerMarcaSeleccionada = function(marca) {
        marcasSeleccionadas = marcasSeleccionadas.filter(m => m !== marca);
        updateMarcasSeleccionadasUI();
        renderMarcasList(document.getElementById('marca-filter-search')?.value || '');
    };

    /**
     * Agrega un color a la lista de seleccionados
     */
    window.agregarColorSeleccionado = function(color) {
        if (!coloresSeleccionados.includes(color)) {
            coloresSeleccionados.push(color);
            updateColoresSeleccionadosUI();
            
            // Limpiar input y ocultar dropdown
            const colorSearch = document.getElementById('color-filter-search');
            const colorDropdown = document.getElementById('color-filter-list');
            if (colorSearch) colorSearch.value = '';
            if (colorDropdown) colorDropdown.classList.add('hidden');
            
            renderColoresList('');
        }
    };

    /**
     * Remueve un color de la lista de seleccionados
     */
    window.removerColorSeleccionado = function(color) {
        coloresSeleccionados = coloresSeleccionados.filter(c => c !== color);
        updateColoresSeleccionadosUI();
        renderColoresList(document.getElementById('color-filter-search')?.value || '');
    };

    /**

[670 more lines in file. Use offset=701 to continue.]
     * Actualiza la UI de marcas seleccionadas
     */
    window.removerTodasLasMarcasSeleccionadas = function() {
        marcasSeleccionadas = [];
        updateMarcasSeleccionadasUI();
        renderMarcasList(document.getElementById('marca-filter-search')?.value || '');
    };

    window.removerTodosLosColoresSeleccionados = function() {
        coloresSeleccionados = [];
        updateColoresSeleccionadosUI();
        renderColoresList(document.getElementById('color-filter-search')?.value || '');
    };

    /**
     * Actualiza la UI de marcas seleccionadas
     */
    function updateMarcasSeleccionadasUI() {
        const container = document.getElementById('marcas-seleccionadas-container');
        if (!container) return;

        if (marcasSeleccionadas.length === 0) {
            container.innerHTML = '';
            container.classList.add('hidden');
            return;
        }

        container.classList.remove('hidden');
        container.innerHTML = `
            <div class="flex flex-wrap gap-1.5 mb-2 max-w-full">
                ${marcasSeleccionadas.map(marca => `
                    <span class="inline-flex items-center max-w-full px-2 py-1 text-xs font-medium text-blue-800 bg-blue-100 rounded dark:bg-blue-900 dark:text-blue-300">
                        <span class="truncate max-w-[140px]">${escapeHtml(marca)}</span>
                        <button type="button" data-remove-marca="${escapeAttr(marca)}"
                                class="ml-1 shrink-0 text-blue-600 hover:text-blue-800 dark:text-blue-400 dark:hover:text-blue-200">
                            <svg class="w-3 h-3" fill="currentColor" viewBox="0 0 20 20">
                                <path fill-rule="evenodd" d="M4.293 4.293a1 1 0 011.414 0L10 8.586l4.293-4.293a1 1 0 111.414 1.414L11.414 10l4.293 4.293a1 1 0 01-1.414 1.414L10 11.414l-4.293 4.293a1 1 0 01-1.414-1.414L8.586 10 4.293 5.707a1 1 0 010-1.414z" clip-rule="evenodd"/>
                            </svg>
                        </button>
                    </span>
                `).join('')}
            </div>
            <div class="text-right mt-1">
                <button data-remove-all-marcas="true" type="button" class="inline-flex items-center px-2.5 py-1 text-xs font-medium text-blue-800 bg-blue-100 rounded-lg hover:bg-blue-200 dark:bg-blue-900 dark:text-blue-300 dark:hover:bg-blue-800">
                    <svg xmlns="http://www.w3.org/2000/svg" class="h-3.5 w-3.5 mr-1" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12" />
                    </svg>
                    Remover todas
                </button>
            </div>
        `;
    }

    /**
     * Actualiza la UI de colores seleccionados
     */
    function updateColoresSeleccionadosUI() {
        const container = document.getElementById('colores-seleccionados-container');
        if (!container) return;

        if (coloresSeleccionados.length === 0) {
            container.innerHTML = '';
            container.classList.add('hidden');
            return;
        }

        container.classList.remove('hidden');
        container.innerHTML = `
            <div class="flex flex-wrap gap-1.5 mb-2 max-w-full">
                ${coloresSeleccionados.map(color => `
                    <span class="inline-flex items-center max-w-full px-2 py-1 text-xs font-medium text-green-800 bg-green-100 rounded dark:bg-green-900 dark:text-green-300">
                        <span class="truncate max-w-[140px]">${escapeHtml(color)}</span>
                        <button type="button" data-remove-color="${escapeAttr(color)}"
                                class="ml-1 shrink-0 text-green-600 hover:text-green-800 dark:text-green-400 dark:hover:text-green-200">
                            <svg class="w-3 h-3" fill="currentColor" viewBox="0 0 20 20">
                                <path fill-rule="evenodd" d="M4.293 4.293a1 1 0 011.414 0L10 8.586l4.293-4.293a1 1 0 111.414 1.414L11.414 10l4.293 4.293a1 1 0 01-1.414 1.414L10 11.414l-4.293 4.293a1 1 0 01-1.414-1.414L8.586 10 4.293 5.707a1 1 0 010-1.414z" clip-rule="evenodd"/>
                            </svg>
                        </button>
                    </span>
                `).join('')}
            </div>
            <div class="text-right mt-1">
                <button data-remove-all-colores="true" type="button" class="inline-flex items-center px-2.5 py-1 text-xs font-medium text-green-800 bg-green-100 rounded-lg hover:bg-green-200 dark:bg-green-900 dark:text-green-300 dark:hover:bg-green-800">
                    <svg xmlns="http://www.w3.org/2000/svg" class="h-3.5 w-3.5 mr-1" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12" />
                    </svg>
                    Remover todos
                </button>
            </div>
        `;
    }

    window.clearVehiculoFilters = function () {
        const form = document.getElementById('filterForm');
        if (!form) return;
        form.querySelectorAll('input[name="marcas"]').forEach(inp => {
            inp.remove();
        });
        form.querySelectorAll('input[name="colores"]').forEach(inp => {
            inp.remove();
        });

        // Limpiar TODOS los checkboxes
        form.querySelectorAll('input[type="checkbox"]').forEach(cb => {
            cb.checked = false;
        });

        // Marcar solo "Activo" en estados
        const activoCheckbox = form.querySelector('input[name="estados"][value="Activo"]');
        if (activoCheckbox) {
            activoCheckbox.checked = true;
        }

        // Limpiar selecciones de marcas y colores EN MEMORIA
        marcasSeleccionadas = [];
        coloresSeleccionados = [];
        updateMarcasSeleccionadasUI();
        updateColoresSeleccionadosUI();

        // Limpiar búsqueda principal
        const searchInput = document.getElementById('simple-search');
        if (searchInput) searchInput.value = '';
        currentSearchTerm = '';

        // Limpiar búsquedas de filtros
        const marcaSearch = document.getElementById('marca-filter-search');
        if (marcaSearch) marcaSearch.value = '';
        const colorSearch = document.getElementById('color-filter-search');
        if (colorSearch) colorSearch.value = '';

        // Ocultar dropdowns de marca y color
        const marcaDropdown = document.getElementById('marca-filter-list');
        if (marcaDropdown) marcaDropdown.classList.add('hidden');
        const colorDropdown = document.getElementById('color-filter-list');
        if (colorDropdown) colorDropdown.classList.add('hidden');

        // Re-renderizar listas sin filtros
        renderMarcasList();
        renderColoresList();

        // Cerrar dropdown de filtros
        const filterButton = document.getElementById('filterDropdownButton');
        if (filterButton) {
            filterButton.click();
        }

        if (history.replaceState) history.replaceState({}, document.title, '/Vehiculo/Index');

        // NO llamar a setupDefaultFilterForm aquí, ya manejamos el estado manualmente
        // window.CommonUtils?.setupDefaultFilterForm?.();

        // Recargar la tabla con página 1 y mostrar mensaje
        currentPage = 1;
        reloadVehiculoTable(1);

    };

    // ===================== Formulario (solo para edición) =====================

    window.loadVehiculoForm = function (id) {
        if (!id) {
            showTableMessage('error', 'ID de vehículo no válido.');
            return;
        }

        const url = `/Vehiculo/FormPartial?id=${id}`;

        window.Peticiones.enviar(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(response => response.text())
            .then(html => {
                document.getElementById("vehiculo-form-container").innerHTML = html;
                const form = document.querySelector('#vehiculo-form-container form[data-validate="true"]');
                if (form && window.FormValidation) window.FormValidation.init(form);
                document.getElementById('form-title').textContent = 'Editando Vehículo';

                // Mostrar el acordeón completo
                const accordion = document.getElementById('accordion-flush');
                if (accordion) {
                    accordion.classList.remove('hidden');
                }

                const accordionBtn = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
                const accordionBody = document.getElementById("accordion-flush-body-1");

                if (accordionBody && accordionBtn) {
                    // Abrir el acordeón usando el botón
                    if (accordionBody.classList.contains('hidden')) {
                        accordionBtn.click();
                        if (accordionBody.classList.contains('hidden')) {
                            accordionBody.classList.remove('hidden');
                            accordionBtn.setAttribute('aria-expanded', 'true');
                        }
                    }
                }

                // 🔄 INICIALIZAR COLOR DESPUÉS DE CARGAR EL FORMULARIO
                setTimeout(async () => {
                    const vehiculoForm = document.getElementById('vehiculo-form');
                    if (vehiculoForm) {
                        const colorDelServidor = vehiculoForm.dataset.color || vehiculoForm.getAttribute('data-color') || '';
                        if (window.VehiculoApi && typeof window.VehiculoApi.initColor === 'function') {
                            window.VehiculoApi.initColor(colorDelServidor);
                        } else if (typeof window.initVehiculoApiSelects === 'function') {
                            window.initVehiculoApiSelects();
                        }
                    }
                }, 50);

                setTimeout(() => {
                    const formContainer = document.getElementById('accordion-flush');
                    if (formContainer) {
                        formContainer.scrollIntoView({ behavior: 'smooth', block: 'start' });
                    }
                }, 100);
            })
            .catch(error => console.error('Error al cargar el formulario:', error));
    };

    window.submitVehiculoAjax = function (form, event) {
        // Prevenir el comportamiento por defecto
        if (event) {
            event.preventDefault();
            event.stopPropagation();
        }

        // Prevenir doble envío
        const submitBtn = document.getElementById('submit-button');
        if (submitBtn && submitBtn.disabled) {
            return false;
        }

        // Deshabilitar botón
        if (submitBtn) {
            submitBtn.disabled = true;
            const originalText = submitBtn.innerHTML;
            submitBtn.innerHTML = `
                <svg class="animate-spin h-5 w-5 mr-2 inline" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24">
                    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4"></circle>
                    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 100-16 8 8 0 000 16zm2 5.291A7.962 7.962 0 014 12H0c0 3.042 1.135 5.824 3 7.938l3-2.647z"></path>
                </svg>
                Guardando...
            `;
            
            // Guardar el HTML original para restaurarlo
            submitBtn.dataset.originalHtml = originalText;
        }
        // Validar patente antes de enviar
        if (!validatePatente()) {
            showFormMessage('error', 'La patente no cumple con el formato requerido.');

            // Re-habilitar botón
            if (submitBtn) {
                submitBtn.disabled = false;
                submitBtn.innerHTML = submitBtn.dataset.originalHtml || 'Guardar';
            }

            return false;
        }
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
            .then (result => {
                document.getElementById('vehiculo-form-container').innerHTML = result.html;
                const replacementForm = document.querySelector('#vehiculo-form-container form[data-validate="true"]');
                if (replacementForm && window.FormValidation) window.FormValidation.init(replacementForm);
                if (window.VehiculoApi && typeof window.VehiculoApi.initColor === 'function') {
                    const colorVal = replacementForm?.dataset?.color || replacementForm?.getAttribute('data-color') || '';
                    window.VehiculoApi.initColor(colorVal);
                }

                if (result.valid) {
                    showFormMessage('success', result.msg || 'Vehículo actualizado correctamente.', 4000);
                    reloadVehiculoTable(getCurrentTablePage());

                    // Cerrar y ocultar el acordeón completo
                    setTimeout(() => {
                        const accordionBody = document.getElementById('accordion-flush-body-1');
                        const accordionBtn = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
                        const accordion = document.getElementById('accordion-flush');
                        
                        // Primero cerrar el body del acordeón si está abierto
                        if (accordionBody && accordionBtn && !accordionBody.classList.contains('hidden')) {
                            accordionBtn.click();
                        }
                        
                        // Luego ocultar todo el acordeón
                        setTimeout(() => {
                            if (accordion) {
                                accordion.classList.add('hidden');
                            }
                        }, 300); // Dar tiempo a la animación de cierre
                    }, 1500);
                } else {
                    const summary = document.getElementById('vehiculo-validation-summary');
                    if (summary && summary.textContent.trim().length > 0) {
                        summary.classList.remove('hidden');
                    }
                    showFormMessage('error', 'Revise los errores del formulario.', 8000);
                }
            })
            .catch(e => {
                console.error('Error:', e);
                showFormMessage('error', 'Error de comunicación con el servidor.', 8000);
            })
            .finally(() => {
                // Re-habilitar botón
                if (submitBtn) {
                    submitBtn.disabled = false;
                    submitBtn.innerHTML = submitBtn.dataset.originalHtml || 'Guardar';
                }
            });

        return false;
    };

    /**
     * Cancela la edición del vehículo y oculta el acordeón de edición.
     */
    window.cancelarEdicionVehiculo = function() {
        // Cerrar el acordeón de edición
        const accordionBody = document.getElementById('accordion-flush-body-1');
        const accordionBtn = document.querySelector('[data-accordion-target="#accordion-flush-body-1"]');
        const accordion = document.getElementById('accordion-flush');
        
        // Cerrar el body del acordeón si está abierto
        if (accordionBody && accordionBtn && !accordionBody.classList.contains('hidden')) {
            accordionBtn.click();
            if (!accordionBody.classList.contains('hidden')) {
                accordionBody.classList.add('hidden');
                accordionBtn.setAttribute('aria-expanded', 'false');
            }
        }
        
        // Ocultar todo el acordeón después de la animación
        setTimeout(() => {
            if (accordion) {
                accordion.classList.add('hidden');
            }
        }, 300);
        
        showTableMessage('info', 'Edición cancelada.');
    };

    // ===================== Modales =====================

    function setupModals() {
        setupDeleteModal();
        setupCatalogoRevisionModal();
    }

    function setupCatalogoRevisionModal() {
        const modalEl = document.getElementById('catalogoRevisionModal');
        if (!modalEl) return;

        const openBtn = document.querySelector('[data-open-catalogo-revision]') || document.getElementById('btn-catalogo-revision');
        const closeBtn = modalEl.querySelector('[data-close-catalogo-revision]');
        const tableBody = document.getElementById('catalogoRevisionTabla');
        const emptyState = document.getElementById('catalogoRevisionVacio');
        const mensajeBox = document.getElementById('catalogoRevisionMensaje');
        const badge = document.getElementById('badge-catalogo-revision');

        const listUrl = modalEl.dataset.listUrl || '/VehicleCatalogueReview/ModalDatos';
        const resolveUrl = modalEl.dataset.resolveUrl || '/VehicleCatalogueReview/ResolveAjax';

        let revisionModalInstance = null;
        function getModal() {
            if (!revisionModalInstance && typeof window.Modal === 'function') {
                revisionModalInstance = new window.Modal(modalEl, {
                    backdrop: 'static',
                    closable: true,
                    onHide: () => { modalEl.classList.add('hidden'); }
                });
            }
            return revisionModalInstance;
        }

        function openModal() {
            const m = getModal();
            if (m) m.show();
            else modalEl.classList.remove('hidden');
            cargarPropuestas();
        }

        function closeModal() {
            const m = getModal();
            if (m) m.hide();
            else modalEl.classList.add('hidden');
        }

        if (openBtn) {
            openBtn.addEventListener('click', (e) => {
                e.preventDefault();
                openModal();
            });
        }

        if (closeBtn) {
            closeBtn.addEventListener('click', (e) => {
                e.preventDefault();
                closeModal();
            });
        }

        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape' && !modalEl.classList.contains('hidden')) {
                closeModal();
            }
        });

        async function cargarPropuestas() {
            if (!tableBody) return;
            tableBody.innerHTML = '<tr><td colspan="5" class="text-center py-6 text-gray-500 dark:text-gray-400">Cargando propuestas pendientes...</td></tr>';
            if (emptyState) emptyState.classList.add('hidden');
            if (mensajeBox) mensajeBox.classList.add('hidden');

            try {
                const resp = await window.Peticiones.enviar(listUrl, { cache: 'no-store' });
                if (!resp.ok) throw new Error('Error al cargar datos');
                const data = await resp.json();
                renderPropuestas(data);
            } catch (err) {
                tableBody.innerHTML = '<tr><td colspan="5" class="text-center py-6 text-red-500">Error al cargar propuestas pendientes.</td></tr>';
            }
        }

        function actualizarBadgeCount(count) {
            if (!badge) return;
            if (count > 0) {
                badge.textContent = count;
                badge.classList.remove('hidden');
            } else {
                badge.textContent = '';
                badge.classList.add('hidden');
            }
        }

        function renderPropuestas(propuestas) {
            if (!tableBody) return;
            tableBody.innerHTML = '';
            actualizarBadgeCount(propuestas ? propuestas.length : 0);

            if (!propuestas || propuestas.length === 0) {
                if (emptyState) emptyState.classList.remove('hidden');
                return;
            }

            if (emptyState) emptyState.classList.add('hidden');

            propuestas.forEach(p => {
                const id = p.vehiculoId || p.VehiculoId || '';
                const tipo = p.tipoVehiculo || p.TipoVehiculo || '';
                const marca = p.marca || p.Marca || '';
                const marcaManual = Boolean(p.marcaManual ?? p.MarcaManual);
                const modelo = p.modelo || p.Modelo || '';
                const modeloManual = Boolean(p.modeloManual ?? p.ModeloManual);

                const tr = document.createElement('tr');
                tr.className = 'border-b dark:border-gray-700 hover:bg-gray-50 dark:hover:bg-gray-700/50';
                tr.dataset.proposalId = id;

                tr.innerHTML = `
                    <td class="px-3 py-3 font-medium text-gray-900 dark:text-white">
                        <span class="inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-blue-100 text-blue-800 dark:bg-blue-900 dark:text-blue-300">
                            ${escapeHtml(tipo)}
                        </span>
                    </td>
                    <td class="px-3 py-3">
                        <div class="font-medium text-gray-900 dark:text-white">${escapeHtml(marca)}</div>
                        ${marcaManual ? '<span class="inline-flex items-center px-1.5 py-0.5 rounded text-[10px] font-semibold bg-amber-100 text-amber-800 dark:bg-amber-900 dark:text-amber-300">Manual</span>' : ''}
                    </td>
                    <td class="px-3 py-3">
                        <div class="font-medium text-gray-900 dark:text-white">${escapeHtml(modelo)}</div>
                        ${modeloManual ? '<span class="inline-flex items-center px-1.5 py-0.5 rounded text-[10px] font-semibold bg-amber-100 text-amber-800 dark:bg-amber-900 dark:text-amber-300">Manual</span>' : ''}
                    </td>
                    <td class="px-3 py-3 space-y-1.5">
                        <div>
                            <label class="block text-[10px] font-medium text-gray-500 dark:text-gray-400">Marca a registrar</label>
                            <input type="text" data-field="brand" value="${escapeHtml(marca)}" placeholder="Marca oficial" maxlength="100" class="bg-gray-50 border border-gray-300 text-gray-900 text-xs rounded p-1.5 block w-full dark:bg-gray-700 dark:border-gray-600 dark:text-white" />
                        </div>
                        <div>
                            <label class="block text-[10px] font-medium text-gray-500 dark:text-gray-400">Modelo a registrar</label>
                            <input type="text" data-field="model" value="${escapeHtml(modelo)}" placeholder="Modelo oficial" maxlength="100" class="bg-gray-50 border border-gray-300 text-gray-900 text-xs rounded p-1.5 block w-full dark:bg-gray-700 dark:border-gray-600 dark:text-white" />
                        </div>
                    </td>
                    <td class="px-3 py-3 text-right">
                        <div class="flex flex-col sm:flex-row gap-1.5 justify-end">
                            <button type="button" data-decision="approve" title="Aprobar e incorporar al catálogo oficial" class="app-button app-button--success text-xs px-2.5 py-1">Aprobar</button>
                            <button type="button" data-decision="link" title="Vincular con datos existentes en catálogo" class="app-button app-button--primary text-xs px-2.5 py-1">Vincular</button>
                            <button type="button" data-decision="discard" title="Descartar propuesta" class="app-button app-button--danger text-xs px-2.5 py-1">Descartar</button>
                        </div>
                    </td>
                `;

                tr.querySelectorAll('button[data-decision]').forEach(btn => {
                    btn.addEventListener('click', async () => {
                        const decision = btn.dataset.decision;
                        const brandInput = tr.querySelector('input[data-field="brand"]');
                        const modelInput = tr.querySelector('input[data-field="model"]');
                        await resolverPropuesta(id, decision, brandInput?.value, modelInput?.value, tr);
                    });
                });

                tableBody.appendChild(tr);
            });
        }

        async function resolverPropuesta(id, decision, brand, model, rowElement) {
            const tokenInput = modalEl.querySelector('input[name="__RequestVerificationToken"]') || document.querySelector('input[name="__RequestVerificationToken"]');
            const fd = new FormData();
            fd.append('id', id);
            fd.append('decision', decision);
            fd.append('brand', (brand || '').trim());
            fd.append('model', (model || '').trim());
            if (tokenInput) fd.append('__RequestVerificationToken', tokenInput.value);

            rowElement.querySelectorAll('button').forEach(b => b.disabled = true);

            try {
                const resp = await window.Peticiones.enviar(resolveUrl, {
                    method: 'POST',
                    body: fd,
                    headers: { 'X-Requested-With': 'XMLHttpRequest' }
                });
                const data = await resp.json();
                if (resp.ok && data.exito) {
                    mostrarMensaje('success', data.mensaje || 'Propuesta procesada correctamente.');
                    await cargarPropuestas();
                    await loadMarcasYColores();
                    if (typeof window.reloadVehiculoTable === 'function') {
                        window.reloadVehiculoTable(undefined, { silent: false, successMessage: 'Filtros actualizados.' });
                    }
                } else {
                    mostrarMensaje('error', data.mensaje || 'Ocurrió un error al procesar la propuesta.');
                    rowElement.querySelectorAll('button').forEach(b => b.disabled = false);
                }
            } catch (err) {
                mostrarMensaje('error', 'Error de comunicación al procesar la propuesta.');
                rowElement.querySelectorAll('button').forEach(b => b.disabled = false);
            }
        }

        function mostrarMensaje(tipo, texto) {
            if (!mensajeBox) return;
            mensajeBox.className = tipo === 'success'
                ? 'mb-4 p-3 text-sm rounded-lg bg-green-50 text-green-800 dark:bg-gray-800 dark:text-green-400 border border-green-200 dark:border-green-800'
                : 'mb-4 p-3 text-sm rounded-lg bg-red-50 text-red-800 dark:bg-gray-800 dark:text-red-400 border border-red-200 dark:border-red-800';
            mensajeBox.textContent = texto;
            mensajeBox.classList.remove('hidden');
        }

        // Consultar cantidad inicial de pendientes para el badge
        window.Peticiones.enviar(listUrl, { cache: 'no-store' })
            .then(r => r.json())
            .then(data => {
                if (Array.isArray(data)) actualizarBadgeCount(data.length);
            })
            .catch(() => {});

        // Abrir automáticamente si viene el query param ?abrirRevision=true
        if (new URLSearchParams(window.location.search).get('abrirRevision') === 'true') {
            openModal();
        }
    }

    function setupDeleteModal() {
        const form = document.getElementById("vehiculoConfirmForm") || document.getElementById("formEliminarVehiculo");
        if (!form || form.dataset.setup === 'true') return;

        form.addEventListener("submit", function (e) {
            e.preventDefault();
            e.stopPropagation();

            const formData = new FormData(this);

            window.Peticiones.enviar(this.action, {
                method: 'POST',
                body: formData,
                headers: { 'X-Requested-With': 'XMLHttpRequest' }
            })
                .then(response => response.json())
                .then(data => {
                    closeVehiculoConfirmModal();
                    if (data.success) {
                        showTableMessage('success', data.message);
                        reloadVehiculoTable(getCurrentTablePage());
                    } else {
                        showTableMessage('error', data.message);
                    }
                })
                .catch(error => {
                    console.error('Error:', error);
                    closeVehiculoConfirmModal();
                    showTableMessage('error', 'Error al procesar la solicitud.');
                });
        });

        form.dataset.setup = 'true';
    }

    window.openVehiculoConfirmModal = function (tipoAccion, id, patente) {
        const modalId = 'vehiculoConfirmModal';
        const modal = document.getElementById(modalId);
        const title = document.getElementById('vehiculoConfirmTitle');
        const message = document.getElementById('vehiculoConfirmMessage');
        const idInput = document.getElementById('vehiculoConfirmId') || document.getElementById('idVehiculoEliminar');
        const submitBtn = document.getElementById('vehiculoConfirmSubmit');
        const form = document.getElementById('vehiculoConfirmForm') || document.getElementById('formEliminarVehiculo');
        const iconWrapper = document.getElementById('vehiculoConfirmIconWrapper');
        const icon = document.getElementById('vehiculoConfirmIcon');

        const esDesactivar = tipoAccion === 'desactivar';

        if (title) title.textContent = esDesactivar ? 'Desactivar Vehículo' : 'Reactivar Vehículo';

        if (message) {
            message.innerHTML = esDesactivar
                ? '¿Confirma desactivar el vehículo con patente <strong>' + escapeHtml(patente) + '</strong>?'
                : '¿Confirma reactivar el vehículo con patente <strong>' + escapeHtml(patente) + '</strong>?';
        }

        if (idInput) idInput.value = id;

        if (form) {
            form.action = esDesactivar ? '/Vehiculo/DeactivateVehiculo' : '/Vehiculo/ReactivateVehiculo';
        }

        if (submitBtn) {
            submitBtn.textContent = esDesactivar ? 'Desactivar' : 'Reactivar';
            submitBtn.className = esDesactivar
                ? 'py-2 px-3 text-sm font-medium text-center text-white bg-red-600 rounded-lg hover:bg-red-700 focus:ring-4 focus:outline-none focus:ring-red-300 dark:bg-red-500 dark:hover:bg-red-600 dark:focus:ring-red-900'
                : 'py-2 px-3 text-sm font-medium text-center text-white bg-green-600 rounded-lg hover:bg-green-700 focus:ring-4 focus:outline-none focus:ring-green-300 dark:bg-green-500 dark:hover:bg-green-600 dark:focus:ring-green-900';
        }

        if (iconWrapper && icon) {
            if (esDesactivar) {
                iconWrapper.className = 'w-12 h-12 rounded-full bg-red-100 dark:bg-red-900 p-2 flex items-center justify-center mx-auto mb-3.5';
                icon.setAttribute('fill', 'currentColor');
                icon.setAttribute('viewBox', '0 0 20 20');
                icon.setAttribute('class', 'w-8 h-8 text-red-600 dark:text-red-400');
                icon.innerHTML = `<path fill-rule="evenodd" d="M10 18a8 8 0 100-16 8 8 0 000 16zm3.707-11.293a1 1 0 00-1.414-1.414L10 7.586 7.707 5.293a1 1 0 00-1.414 1.414L8.586 10l-2.293 2.293a1 1 0 001.414 1.414L10 11.414l2.293 2.293a1 1 0 001.414-1.414L11.414 10l2.293-2.293z" clip-rule="evenodd"/>`;
            } else {
                iconWrapper.className = 'w-12 h-12 rounded-full bg-green-100 dark:bg-green-900 p-2 flex items-center justify-center mx-auto mb-3.5';
                icon.setAttribute('fill', 'currentColor');
                icon.setAttribute('viewBox', '0 0 24 24');
                icon.setAttribute('class', 'w-8 h-8 text-green-500 dark:text-green-400');
                icon.innerHTML = `<path fill-rule="evenodd" d="M2.25 12c0-5.385 4.365-9.75 9.75-9.75s9.75 4.365 9.75 9.75-4.365 9.75-9.75 9.75S2.25 17.385 2.25 12Zm13.36-1.814a.75.75 0 1 0-1.22-.872l-3.236 4.53L9.53 12.22a.75.75 0 0 0-1.06 1.06l2.25 2.25a.75.75 0 0 0 1.14-.094l3.75-5.25Z" clip-rule="evenodd"/>`;
            }
        }

        abrirModal(modalId);
    };

    window.closeVehiculoConfirmModal = function () {
        cerrarModal('vehiculoConfirmModal');
    };

    window.submitVehiculoEstado = function (form) {
        const fd = new FormData(form);
        window.Peticiones.enviar(form.action, {
            method: 'POST',
            body: fd,
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        })
            .then(r => {
                if (!r.ok) throw new Error('Estado HTTP ' + r.status);
                return r.json();
            })
            .then(data => {
                closeVehiculoConfirmModal();
                if (data.success) {
                    const accion = form.action.includes('Deactivate') ? 'desactivado' : 'reactivado';
                    showTableMessage('success', `Vehículo ${accion} correctamente.`);
                } else {
                    showTableMessage('error', data.message || 'No se pudo completar la acción.');
                }
                reloadVehiculoTable(getCurrentTablePage());
            })
            .catch(err => {
                console.error('submitVehiculoEstado error:', err);
                closeVehiculoConfirmModal();
                showTableMessage('error', 'No se pudo completar la acción.');
            });
        return false;
    };

    // ===================== Mensajería =====================

    function showFormMessage(type, message, disappearMs = 5000) {
        if (window.Notificaciones && typeof window.Notificaciones.mostrar === 'function') {
            return window.Notificaciones.mostrar(message, type);
        }
    }

    function showTableMessage(type, msg, disappearMs = 5000) {
        if (window.Notificaciones && typeof window.Notificaciones.mostrar === 'function') {
            return window.Notificaciones.mostrar(msg, type);
        }
    }

    // ===================== Utilidades =====================

    function getFlowbiteModal(modalEl) {
        if (!modalEl || typeof window !== 'object' || typeof window.Modal === 'undefined') return null;
        
        // 🔒 NUEVO: backdrop 'static' y closable false para que NO se cierre clickeando fuera
        const opts = { backdrop: 'static', closable: false };
   
        if (typeof Modal.getInstance === 'function') {
            const existing = Modal.getInstance(modalEl);
            if (existing) return existing;
   }
        if (typeof Modal.getOrCreateInstance === 'function') {
     return Modal.getOrCreateInstance(modalEl, opts);
        }
        try { return new Modal(modalEl, opts); } catch { return null; }
    }

    function abrirModal(modalId) {
        const modal = document.getElementById(modalId);
        if (!modal) return;

        try {
            const inst = getFlowbiteModal(modal);
            if (inst && typeof inst.show === 'function') {
                inst.show();
                return;
            }
        } catch { }

        modal.classList.remove('hidden');
        modal.setAttribute('aria-hidden', 'false');
    }

    function cerrarModal(modalId) {
        const modal = document.getElementById(modalId);
        if (!modal) return;

        try {
            const inst = getFlowbiteModal(modal);
            if (inst && typeof inst.hide === 'function') {
                inst.hide();
            }
        } catch { }

        modal.classList.add('hidden');
        modal.setAttribute('aria-hidden', 'true');
        document.querySelectorAll('[modal-backdrop]').forEach(b => b.remove());
        document.body.classList.remove('overflow-hidden');
    }

    // ===================== Código actualizado =====================

    /**
     * Abre un modal con las personas asociadas al vehículo
     */
    window.openVehiculoAsociadosModal = async function (vehiculoId) {
        if (!vehiculoId) {
            showTableMessage('error', 'ID de vehículo no válido');
            return;
        }

        try {
            // Obtener las personas asociadas al vehículo
            const response = await window.Peticiones.enviar(`/Vehiculo/AsociadosPartial?id=${encodeURIComponent(vehiculoId)}`, {
                headers: { 'X-Requested-With': 'XMLHttpRequest' }
            });

            if (!response.ok) {
                throw new Error('Error al obtener personas asociadas al vehículo');
            }

            const html = await response.text();

            // Crear modal dinámicamente
            const existingModal = document.getElementById('vehiculo-asociados-modal');
            if (existingModal) {
                existingModal.remove();
            }

            const modalHTML = `
                <div id="vehiculo-asociados-modal" tabindex="-1" aria-hidden="true" class="hidden overflow-y-auto overflow-x-hidden fixed top-0 right-0 left-0 z-50 justify-center items-center w-full md:inset-0 h-[calc(100%-1rem)] max-h-full">
                    <div class="relative p-4 w-full max-w-2xl max-h-full">
                        <div class="relative bg-white rounded-lg shadow dark:bg-gray-700">
                            <div class="flex items-center justify-between p-4 md:p-5 border-b rounded-t dark:border-gray-600">
                                <h3 class="text-xl font-semibold text-gray-900 dark:text-white">
                                    Personas asociadas al vehículo
                                </h3>
                                <button type="button" onclick="closeVehiculoAsociadosModal()" class="text-gray-400 bg-transparent hover:bg-gray-200 hover:text-gray-900 rounded-lg text-sm w-8 h-8 ms-auto inline-flex justify-center items-center dark:hover:bg-gray-600 dark:hover:text-white">
                                    <svg class="w-3 h-3" aria-hidden="true" xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 14 14">
                                        <path stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="m1 1 6 6m0 0 6 6M7 7l6-6M7 7l-6 6"/>
                                    </svg>
                                    <span class="sr-only">Cerrar modal</span>
                                </button>
                            </div>
                            <div class="p-4 md:p-5 space-y-4">
                                ${html}
                            </div>
                            <div class="flex items-center p-4 md:p-5 border-t border-gray-200 rounded-b dark:border-gray-600">
                                <button onclick="closeVehiculoAsociadosModal()" type="button" class="text-white bg-blue-700 hover:bg-blue-800 focus:ring-4 focus:outline-none focus:ring-blue-300 font-medium rounded-lg text-sm px-5 py-2.5 text-center dark:bg-blue-600 dark:hover:bg-blue-700 dark:focus:ring-blue-800">Cerrar</button>
                            </div>
                        </div>
                    </div>
                </div>
            `;

            document.body.insertAdjacentHTML('beforeend', modalHTML);

            // Abrir modal
            const modal = document.getElementById('vehiculo-asociados-modal');
            if (modal) {
                // Intentar usar Flowbite si está disponible
                try {
                    if (typeof Modal !== 'undefined') {
                        const modalInstance = new Modal(modal, {
                            backdrop: 'dynamic',
                            closable: true
                        });
                        modalInstance.show();
                        window._vehiculoAsociadosModal = modalInstance;
                        return;
                    }
                } catch (e) {
                    console.log('Flowbite Modal no disponible, usando fallback');
                }

                // Fallback sin Flowbite
                modal.classList.remove('hidden');
                modal.classList.add('flex');
                modal.setAttribute('aria-hidden', 'false');
                document.body.classList.add('overflow-hidden');
            }
        } catch (error) {
            console.error('Error al abrir modal de personas asociadas:', error);
            showTableMessage('error', 'Error al cargar los personas asociadas al vehículo');
        }
    };

    /**
     * Cierra el modal de personas asociadas al vehículo
     */
    window.closeVehiculoAsociadosModal = function () {
        const modal = document.getElementById('vehiculo-asociados-modal');
        if (!modal) return;

        // Intentar cerrar con Flowbite
        if (window._vehiculoAsociadosModal && typeof window._vehiculoAsociadosModal.hide === 'function') {
            window._vehiculoAsociadosModal.hide();
            window._vehiculoAsociadosModal = null;
        } else {
            // Fallback
            modal.classList.add('hidden');
            modal.classList.remove('flex');
            modal.setAttribute('aria-hidden', 'true');
            document.body.classList.remove('overflow-hidden');
        }

        // Remover modal del DOM después de un delay para animación
        setTimeout(() => {
            if (modal && modal.parentNode) {
                modal.remove();
            }
        }, 300);
    };

    function performServerSearch(searchTerm = '', filterOptions = { silent: true }) {
        // Persistir búsqueda activa
        currentSearchTerm = searchTerm;

        // Obtener filtros actuales
        const filterForm = document.getElementById('filterForm');
        const params = new URLSearchParams();

        if (filterForm) {
            appendFormDataToParams(params, filterForm);
        }

        // Agregar término de búsqueda y ordenamiento
        params.set('searchTerm', searchTerm);
        params.set('pageNumber', '1');
        params.set('sortBy', currentSortBy);
        params.set('sortOrder', currentSortOrder);

        const url = `/Vehiculo/SearchPartial?${params.toString()}`;

        return applyVehiculoTable(url, undefined, filterOptions);
    }

})();
