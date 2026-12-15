(() => {
    const MODAL_ID = 'lavado-excedido-blocking-modal';
    const CHECK_INTERVAL_MS = 60000;

    function extractDetailLavadoId(pathname) {
        if (!pathname || typeof pathname !== 'string') return null;
        const match = pathname.match(/^\/Lavados\/Detalle\/([^/?#]+)/i);
        if (!match) return null;
        try {
            return decodeURIComponent(match[1]);
        } catch {
            return match[1];
        }
    }

    function formatMinutes(totalMinutes) {
        const mins = Math.max(0, Math.round(Number(totalMinutes) || 0));
        const hours = Math.floor(mins / 60);
        const rem = mins % 60;
        if (hours === 0) return `${rem} min`;
        if (rem === 0) return `${hours} h`;
        return `${hours} h ${rem} min`;
    }

    function shouldBlockCurrentPage(pathname, excedidos) {
        if (!Array.isArray(excedidos) || excedidos.length === 0) return false;
        const currentDetailId = extractDetailLavadoId(pathname);
        if (!currentDetailId) return true;
        return !excedidos.some(item => item && item.id === currentDetailId);
    }

    function escapeHtml(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    let keydownBound = false;

    function handleKeydown(e) {
        if (e.key === 'Escape' && document.getElementById(MODAL_ID)) {
            e.preventDefault();
            e.stopPropagation();
        }
    }

    function removeBlockingModal() {
        const existing = document.getElementById(MODAL_ID);
        if (existing) existing.remove();
        if (document.body) {
            document.body.style.overflow = '';
        }
        if (keydownBound) {
            document.removeEventListener('keydown', handleKeydown, true);
            keydownBound = false;
        }
    }

    function renderBlockingModal(excedidos) {
        if (typeof document === 'undefined' || !document.body) return;

        let modal = document.getElementById(MODAL_ID);
        if (!modal) {
            modal = document.createElement('div');
            modal.id = MODAL_ID;
            modal.setAttribute('role', 'alertdialog');
            modal.setAttribute('aria-modal', 'true');
            modal.setAttribute('aria-labelledby', 'lavado-excedido-title');
            modal.className = 'fixed inset-0 z-[9998] flex items-center justify-center bg-gray-900/80 backdrop-blur-sm p-4 overflow-y-auto';
            document.body.appendChild(modal);
        }

        const itemsHtml = excedidos.map(item => {
            const pendientes = Array.isArray(item.serviciosPendientes) && item.serviciosPendientes.length > 0
                ? item.serviciosPendientes.map(escapeHtml).join(', ')
                : 'Servicios pendientes de cierre';
            const detalleUrl = escapeHtml(item.detalleUrl || `/Lavados/Detalle/${item.id}`);
            return `
                <li class="p-3 rounded-lg border border-red-200 bg-red-50 dark:bg-red-900/20 dark:border-red-800 flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3">
                    <div class="text-left">
                        <p class="text-sm font-semibold text-gray-900 dark:text-white">
                            ${escapeHtml(item.vehiculoPatente)} — ${escapeHtml(item.clienteNombre)}
                        </p>
                        <p class="text-xs text-gray-700 dark:text-gray-300 mt-0.5">
                            Pendiente: ${pendientes}
                        </p>
                        <p class="text-xs font-medium text-red-700 dark:text-red-300 mt-1">
                            Transcurrido: ${formatMinutes(item.minutosTranscurridos)} (máximo permitido: ${formatMinutes(item.duracionMaximaMinutos)})
                        </p>
                    </div>
                    <a href="${detalleUrl}"
                       class="inline-flex items-center justify-center px-3 py-2 text-xs font-medium text-white bg-red-600 rounded-lg hover:bg-red-700 focus:ring-4 focus:outline-none focus:ring-red-300 dark:bg-red-500 dark:hover:bg-red-600 shrink-0">
                        Ir a finalizar / gestionar
                    </a>
                </li>
            `;
        }).join('');

        modal.innerHTML = `
            <div class="relative w-full max-w-xl bg-white dark:bg-gray-800 rounded-xl shadow-2xl border border-red-300 dark:border-red-700 p-6">
                <div class="flex items-start gap-3 mb-4">
                    <div class="w-10 h-10 rounded-full bg-red-100 dark:bg-red-900/50 flex items-center justify-center shrink-0">
                        <svg class="w-6 h-6 text-red-600 dark:text-red-400" fill="none" stroke="currentColor" stroke-width="2" viewBox="0 0 24 24" aria-hidden="true">
                            <path stroke-linecap="round" stroke-linejoin="round" d="M12 9v3.75m9-.75a9 9 0 1 1-18 0 9 9 0 0 1 18 0Zm-9 3.75h.008v.008H12v-.008Z" />
                        </svg>
                    </div>
                    <div>
                        <h3 id="lavado-excedido-title" class="text-lg font-bold text-gray-900 dark:text-white">
                            Lavado con tiempo máximo excedido
                        </h3>
                        <p class="text-sm text-gray-600 dark:text-gray-300 mt-1">
                            Tenés lavados asignados que superaron su duración estimada más el margen de tolerancia. Debés finalizar o cancelar sus servicios pendientes antes de continuar operando en el sistema.
                        </p>
                    </div>
                </div>
                <ul class="space-y-2.5 max-h-72 overflow-y-auto">${itemsHtml}</ul>
            </div>
        `;

        document.body.style.overflow = 'hidden';
        if (!keydownBound) {
            document.addEventListener('keydown', handleKeydown, true);
            keydownBound = true;
        }
    }

    async function checkLavadosExcedidos() {
        if (typeof fetch !== 'function' || typeof window === 'undefined') return;
        try {
            const response = await fetch('/Lavados/LavadosExcedidos', {
                method: 'GET',
                credentials: 'same-origin',
                cache: 'no-store'
            });
            if (!response.ok) return;
            const data = await response.json();
            const excedidos = Array.isArray(data?.excedidos) ? data.excedidos : [];
            if (shouldBlockCurrentPage(window.location.pathname, excedidos)) {
                renderBlockingModal(excedidos);
            } else {
                removeBlockingModal();
            }
        } catch {
            // Silencioso para no interrumpir la navegación ante fallos transitorios de red.
        }
    }

    if (typeof document !== 'undefined' && typeof window !== 'undefined') {
        document.addEventListener('DOMContentLoaded', () => {
            checkLavadosExcedidos();
            setInterval(checkLavadosExcedidos, CHECK_INTERVAL_MS);
        });
        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'visible') {
                checkLavadosExcedidos();
            }
        });
    }

    if (typeof module !== 'undefined' && module.exports) {
        module.exports = {
            extractDetailLavadoId,
            formatMinutes,
            shouldBlockCurrentPage,
            renderBlockingModal,
            removeBlockingModal,
            checkLavadosExcedidos,
            MODAL_ID
        };
    }
})();
