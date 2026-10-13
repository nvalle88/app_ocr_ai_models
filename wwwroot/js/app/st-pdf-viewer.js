/* ============================================================================
   REQ-019 — Visor de documentos del Área Studio (Nexus IA)
   ----------------------------------------------------------------------------
   Visor PDF propio montado sobre PDF.js (wwwroot/lib/pdfjs), NO sobre el
   visor nativo del navegador.

   Render en SCROLL CONTINUO: todas las hojas apiladas en un único contenedor
   con scroll; cada hoja se pinta a <canvas> de forma perezosa cuando se acerca
   a la vista. Bajar con el scroll avanza de hoja (no hay que cambiar de página
   a mano), hay una sola barra de scroll, y el resaltado es de la hoja del
   documento abierto (al cambiar de documento se limpia).

   Uso:
       var v = StPdfViewer.create(document.getElementById('host'), {
           url:       '/Nexus/DownloadCaseDocument?...&inline=true',
           nombre:    'FACTURA.pdf',
           pagina:    2,
           etiquetas: { 2: [{ texto: 'PRO-FACTURA', clase: 'fam-pro' }] }
       });
       v.irAPagina(4);
   ========================================================================= */
(function (global) {
    'use strict';

    var WORKER_URL = '/lib/pdfjs/pdf.worker.min.js';

    // Cachés a nivel de página: reabrir el mismo documento es instantáneo.
    var cacheDocs = {};   // url -> Promise<PDFDocumentProxy>
    var cacheTexto = {};  // url -> { pagina: textoEnMinusculas }

    function lib() {
        var l = global.pdfjsLib;
        if (l && !lib._init) {
            l.GlobalWorkerOptions.workerSrc = WORKER_URL;
            lib._init = true;
        }
        return l;
    }

    // La rotación con que se ve una hoja: la que trae el PDF (/Rotate; la liquidación de Armonix viene vertical con 90°
    // para verse apaisada) más la que el auditor le dio con el botón. Pasarle a pdf.js solo la del botón borraba la del PDF.
    function rotacionDe(page, extra) { return (((page.rotate || 0) + (extra || 0)) % 360 + 360) % 360; }

    function el(tag, cls, html) {
        var n = document.createElement(tag);
        if (cls) n.className = cls;
        if (html != null) n.innerHTML = html;
        return n;
    }

    // Preferencia de este navegador: miniaturas visibles u ocultas. Si el almacenamiento
    // está bloqueado (ventana privada), se muestran, que es lo de siempre.
    var PREF_MINIS = 'stpdf.miniaturas';
    function prefSinMiniaturas() {
        try { return window.localStorage.getItem(PREF_MINIS) === 'ocultas'; } catch (e) { return false; }
    }
    function guardarPrefSinMiniaturas(ocultas) {
        try { window.localStorage.setItem(PREF_MINIS, ocultas ? 'ocultas' : 'visibles'); } catch (e) { }
    }

    var tareasDocs = {};  // url -> loadingTask (para avisar el avance de la descarga)

    /**
     * Abre el PDF. Con servidor que acepta rangos (los documentos del caso) PDF.js pide solo los
     * trozos que necesita (disableAutoFetch): la primera hoja sale sin esperar el archivo entero.
     * alAvanzar({loaded,total}) recibe el avance de la descarga.
     */
    // ── Precarga en segundo plano: los PDF de la pantalla se bajan de a UNO, con prioridad baja,
    //    para que al hacer clic ya estén. Tope de memoria y de tamaño por archivo; lo precargado
    //    se entrega a PDF.js desde memoria (sin volver a la red).
    var bytesDocs = {};                       // url -> Promise<ArrayBuffer>
    var hoja1 = {};                           // url -> canvas con la hoja 1 ya pintada (provisional)
    var colaPrecarga = [], precargando = false, bytesPrecargados = 0;
    var precargaEnCurso = null;               // { url, ctl } lo que se está bajando ahora
    var precargaPausada = false;              // mientras el auditor abre un documento: todo el ancho para ese
    var PRECARGA_TOPE = 150 * 1048576, PRECARGA_MAX_ARCHIVO = 30 * 1048576;

    function precargar(lista) {
        (lista || []).forEach(function (d) {
            var url = typeof d === 'string' ? d : (d && d.url), nombre = d && d.nombre;
            if (!url || (nombre && !/\.pdf$/i.test(nombre))) return;          // solo PDF
            if (cacheDocs[url] || bytesDocs[url] || colaPrecarga.indexOf(url) >= 0) return;
            colaPrecarga.push(url);
        });
        siguientePrecarga();
    }
    /** El auditor abre un documento: se corta lo que se bajaba en segundo plano (vuelve al frente
     *  de la cola) para que su documento tenga toda la conexión. */
    function pausarPrecarga() {
        precargaPausada = true;
        if (precargaEnCurso && precargaEnCurso.ctl) {
            var u = precargaEnCurso.url;
            try { precargaEnCurso.ctl.abort(); } catch (e) { }
            if (colaPrecarga.indexOf(u) < 0) colaPrecarga.unshift(u);
        }
    }
    function reanudarPrecarga() {
        if (!precargaPausada) return;
        precargaPausada = false;
        setTimeout(siguientePrecarga, 400);
    }

    function siguientePrecarga() {
        if (precargando || precargaPausada || !colaPrecarga.length || bytesPrecargados >= PRECARGA_TOPE) return;
        var url = colaPrecarga.shift();
        if (cacheDocs[url] || bytesDocs[url]) { siguientePrecarga(); return; }
        precargando = true;
        var ctl = global.AbortController ? new AbortController() : null;
        precargaEnCurso = { url: url, ctl: ctl };
        var p = fetch(url, { credentials: 'same-origin', priority: 'low', signal: ctl ? ctl.signal : undefined }).then(function (r) {
            if (!r.ok) throw new Error('HTTP ' + r.status);
            var largo = parseInt(r.headers.get('Content-Length') || '0', 10);
            if (largo > PRECARGA_MAX_ARCHIVO) { try { r.body.cancel(); } catch (e) { } throw new Error('muy grande para precargar'); }
            return r.arrayBuffer();
        }).then(function (buf) { bytesPrecargados += buf.byteLength; p._listo = true; return buf; });
        bytesDocs[url] = p;
        p.then(function () {
            // Bajado: también se ABRE en segundo plano (PDF.js lo interpreta y deja lista la hoja 1);
            // al hacer clic solo falta pintarla. Si el auditor ya lo abrió, esto no hace nada.
            return abrirDocumento(url).then(function (doc) { return doc.getPage(1); }).then(function (page) {
                // la hoja 1 se pinta YA, fuera de pantalla (900 px de ancho): al hacer clic se muestra al
                // instante mientras se pinta la versión nítida (un escaneo grande tarda ~1,3 s en decodificarse)
                var vp0 = page.getViewport({ scale: 1 }), vp = page.getViewport({ scale: 900 / vp0.width });
                var lienzo = document.createElement('canvas');
                lienzo.width = Math.ceil(vp.width); lienzo.height = Math.ceil(vp.height);
                return page.render({ canvasContext: lienzo.getContext('2d'), viewport: vp }).promise.then(function () {
                    if (Object.keys(hoja1).length < 24) hoja1[url] = lienzo;
                });
            });
        }).catch(function () { if (bytesDocs[url] === p) delete bytesDocs[url]; })
         .then(function () { precargando = false; precargaEnCurso = null; setTimeout(siguientePrecarga, 150); });
    }

    function abrirDocumento(url, alAvanzar) {
        // A medio bajar: se corta y se abre por partes (la hoja 1 llega antes que el archivo entero).
        if (!cacheDocs[url] && bytesDocs[url] && !bytesDocs[url]._listo) {
            if (precargaEnCurso && precargaEnCurso.url === url && precargaEnCurso.ctl) { try { precargaEnCurso.ctl.abort(); } catch (e) { } }
            delete bytesDocs[url];
        }
        // ya precargado: se abre desde memoria; si falla, va a la red
        if (!cacheDocs[url] && bytesDocs[url]) {
            var enMemoria = bytesDocs[url];
            delete bytesDocs[url];
            cacheDocs[url] = enMemoria.then(function (buf) {
                return lib().getDocument({ data: new Uint8Array(buf), isEvalSupported: false }).promise;
            }).catch(function () { delete cacheDocs[url]; return abrirDocumento(url, alAvanzar); });
            return cacheDocs[url];
        }
        if (!cacheDocs[url]) {
            // Se baja EN FLUJO (el archivo entero, limitado por el ancho de banda). Probado 30-sep: pedir solo
            // trozos (disableStream) fue PEOR — cada trozo es un viaje al servidor y van en serie
            // (6,9 MB: 12 s en trozos vs 3–5 s en flujo).
            var tarea = lib().getDocument({ url: url, isEvalSupported: false, disableAutoFetch: true, rangeChunkSize: 262144 });
            tarea._oyentes = [];
            tarea.onProgress = function (p) {
                tarea._oyentes.forEach(function (f) { try { f(p); } catch (e) { } });
            };
            tareasDocs[url] = tarea;
            cacheDocs[url] = tarea.promise
                .catch(function (e) { delete cacheDocs[url]; delete tareasDocs[url]; throw e; });
        }
        if (alAvanzar && tareasDocs[url]) tareasDocs[url]._oyentes.push(alAvanzar);
        return cacheDocs[url];
    }

    function mb(bytes) { return (bytes / 1048576).toFixed(bytes >= 10485760 ? 0 : 1).replace('.', ',') + ' MB'; }

    // ── El visor ────────────────────────────────────────────────────────────
    function Visor(host, opts) {
        this.host = host;
        this.opts = opts || {};
        this.url = null;
        this.nombre = '';
        this.doc = null;
        this.pagina = 1;
        this.total = 1;
        this.zoom = 1;
        this.ajustarAncho = true;
        this.rotacion = 0;
        this.etiquetas = {};
        this.paginas = [];       // por hoja: { wrap, canvas, capa, rendered, w, h }
        this._io = null;
        this._scrollTimer = null;
        this.miniaturasHechas = false;
        this._construir();
    }

    Visor.prototype._construir = function () {
        var self = this;
        this.host.innerHTML = '';
        this.host.classList.add('stpdf');

        // ── Barra de herramientas ──
        var bar = el('div', 'stpdf-bar');

        // Mostrar u ocultar la tira de miniaturas. Con un documento de una o dos hojas
        // la tira solo le quita ancho a la hoja; se recuerda en este navegador.
        var miniG = el('span', 'stpdf-grp stpdf-grp-minis');
        this.bMinis = el('button', 'stpdf-btn stpdf-btn-minis', '<i class="fa fa-columns"></i>');
        this.bMinis.type = 'button';
        miniG.appendChild(this.bMinis);
        // opts.sinMiniaturas: la pantalla ya muestra las hojas en otro lado (Auditoría de Casos
        // las lista bajo cada documento); la tira y su botón sobran.
        this.sinMinis = this.opts.sinMiniaturas ? true : prefSinMiniaturas();
        if (this.opts.sinMiniaturas) miniG.style.display = 'none';
        this._marcarMiniaturas();

        var navG = el('span', 'stpdf-grp');
        this.bPrev = el('button', 'stpdf-btn', '<i class="fa fa-chevron-left"></i>');
        this.bPrev.title = 'Hoja anterior';
        this.inPag = el('input', 'stpdf-pag');
        this.inPag.type = 'text';
        this.lblTotal = el('span', 'stpdf-total', '/ 1');
        this.bNext = el('button', 'stpdf-btn', '<i class="fa fa-chevron-right"></i>');
        this.bNext.title = 'Hoja siguiente';
        navG.appendChild(this.bPrev);
        navG.appendChild(this.inPag);
        navG.appendChild(this.lblTotal);
        navG.appendChild(this.bNext);

        var zoomG = el('span', 'stpdf-grp');
        this.bMenos = el('button', 'stpdf-btn', '<i class="fa fa-search-minus"></i>');
        this.bMenos.title = 'Reducir';
        this.lblZoom = el('span', 'stpdf-zoom', '—');
        this.bMas = el('button', 'stpdf-btn', '<i class="fa fa-search-plus"></i>');
        this.bMas.title = 'Ampliar';
        this.bFit = el('button', 'stpdf-btn', '<i class="fa fa-arrows-h"></i>');
        this.bFit.title = 'Ajustar al ancho';
        this.bRot = el('button', 'stpdf-btn', '<i class="fa fa-repeat"></i>');
        this.bRot.title = 'Girar 90 grados';
        [this.bMenos, this.lblZoom, this.bMas, this.bFit, this.bRot]
            .forEach(function (n) { zoomG.appendChild(n); });

        var busG = el('span', 'stpdf-grp stpdf-grp-buscar');
        this.inBuscar = el('input', 'stpdf-buscar');
        this.inBuscar.type = 'search';
        this.inBuscar.placeholder = 'Buscar en el documento...';
        this.bBuscar = el('button', 'stpdf-btn', '<i class="fa fa-search"></i>');
        this.bBuscar.title = 'Buscar';
        this.lblBuscar = el('span', 'stpdf-hits');
        busG.appendChild(this.inBuscar);
        busG.appendChild(this.bBuscar);
        busG.appendChild(this.lblBuscar);

        // Descargar el documento abierto, con su nombre original (el servidor lo entrega como
        // adjunto con inline=false; el visor propio no tenía cómo bajarlo).
        var descG = el('span', 'stpdf-grp');
        this.bDescargar = el('button', 'stpdf-btn', '<i class="fa fa-download"></i>');
        this.bDescargar.type = 'button';
        this.bDescargar.title = 'Descargar el documento';
        this.bDescargar.disabled = true;
        descG.appendChild(this.bDescargar);

        bar.appendChild(miniG);
        bar.appendChild(navG);
        bar.appendChild(zoomG);
        bar.appendChild(descG);
        bar.appendChild(busG);

        // ── Tags de la hoja visible ──
        this.barTags = el('div', 'stpdf-tags');

        // ── Cuerpo: miniaturas + contenedor con scroll (hojas apiladas) ──
        var cuerpo = el('div', 'stpdf-body');
        this.minis = el('div', 'stpdf-minis');
        this.lienzoWrap = el('div', 'stpdf-scroll');
        cuerpo.appendChild(this.minis);
        cuerpo.appendChild(this.lienzoWrap);

        this.aviso = el('div', 'stpdf-aviso');
        this.aviso.style.display = 'none';

        // Estado de carga SOBRE el documento (no bloquea el resto de la pantalla): se ve que se
        // está abriendo, cuánto va y de cuánto; un clic repetido no vuelve a empezar.
        this.cargando = el('div', 'stpdf-cargando',
            '<div class="stpdf-cargando-box"><div class="stpdf-spin"></div>' +
            '<b class="stpdf-cargando-tit"></b><div class="stpdf-barra is-indef"><i></i></div>' +
            '<small class="stpdf-cargando-det">Conectando…</small></div>');
        cuerpo.appendChild(this.cargando);

        this.host.appendChild(bar);
        this.host.appendChild(this.barTags);
        this.host.appendChild(this.aviso);
        this.host.appendChild(cuerpo);

        // ── Eventos ──
        this.bPrev.onclick = function () { self.irAPagina(self.pagina - 1); };
        this.bNext.onclick = function () { self.irAPagina(self.pagina + 1); };
        this.inPag.onchange = function () { self.irAPagina(parseInt(self.inPag.value, 10)); };
        this.bMenos.onclick = function () { self._zoom(self._escalaActual() / 1.25); };
        this.bMas.onclick = function () { self._zoom(self._escalaActual() * 1.25); };
        this.bMinis.onclick = function () {
            self.sinMinis = !self.sinMinis;
            guardarPrefSinMiniaturas(self.sinMinis);
            self._marcarMiniaturas();
            // Al volver a mostrarlas se hacen si todavía no se hicieron.
            if (!self.sinMinis) self._miniaturas();
            // La hoja gana o pierde el ancho de la tira: se reajusta si va al ancho.
            if ((self.doc || self._esImagen()) && self.ajustarAncho) self._relayout();
        };
        this.bFit.onclick = function () { self.ajustarAncho = true; self._relayout(); };
        this.bRot.onclick = function () { self.rotacion = (self.rotacion + 90) % 360; self._relayout(); };
        this.bBuscar.onclick = function () { self.buscar(self.inBuscar.value); };
        this.bDescargar.onclick = function () { self.descargar(); };
        this.inBuscar.onkeydown = function (e) {
            if (e.key === 'Enter') { e.preventDefault(); self.buscar(self.inBuscar.value); }
        };

        // El scroll del contenedor define en qué hoja estás
        this.lienzoWrap.addEventListener('scroll', function () {
            clearTimeout(self._scrollTimer);
            self._scrollTimer = setTimeout(function () { self._paginaVisible(); }, 90);
        });

        // Teclado: flechas para hojear, +/- para zoom (con el visor enfocado)
        this.host.tabIndex = 0;
        this.host.addEventListener('keydown', function (e) {
            if (e.target === self.inBuscar || e.target === self.inPag) return;
            if (e.key === 'ArrowRight' || e.key === 'PageDown') { self.irAPagina(self.pagina + 1); e.preventDefault(); }
            else if (e.key === 'ArrowLeft' || e.key === 'PageUp') { self.irAPagina(self.pagina - 1); e.preventDefault(); }
            else if (e.key === '+') { self._zoom(self._escalaActual() * 1.25); e.preventDefault(); }
            else if (e.key === '-') { self._zoom(self._escalaActual() / 1.25); e.preventDefault(); }
        });

        // Ctrl + rueda (o el pellizco del touchpad, que llega igual): zoom sobre el punto del ratón, sin
        // ampliar toda la página del navegador. Se agrupan los eventos: un PDF se repinta en cada zoom.
        this.lienzoWrap.addEventListener('wheel', function (e) {
            if (!e.ctrlKey && !e.metaKey) return;
            if (!self.doc && !self._esImagen()) return;
            e.preventDefault();
            self._zoomMeta = (self._zoomMeta || self._escalaActual()) * Math.exp(-e.deltaY * 0.0015);
            self._zoomPunto = [e.clientX, e.clientY];
            if (self._zoomTimer) return;
            self._zoomTimer = setTimeout(function () {
                var z = self._zoomMeta; self._zoomMeta = null; self._zoomTimer = null;
                self._zoomEn(z, self._zoomPunto[0], self._zoomPunto[1]);
            }, 60);
        }, { passive: false });

        // Arrastrar con el clic apretado mueve la hoja (como una mano), cuando no cabe en el visor.
        // Si el clic empieza sobre el TEXTO de un PDF se deja seleccionar, como siempre.
        var arrastre = null;
        this.lienzoWrap.addEventListener('mousedown', function (e) {
            if (e.button !== 0) return;
            var cont = self.lienzoWrap;
            if (cont.scrollWidth <= cont.clientWidth + 1 && cont.scrollHeight <= cont.clientHeight + 1) return;
            if (e.target.closest && e.target.closest('.textLayer span, a, button, input, .stpdf-marca')) return;
            arrastre = { x: e.clientX, y: e.clientY, l: cont.scrollLeft, t: cont.scrollTop, movio: false };
            e.preventDefault();   // ni arrastre nativo de la imagen ni selección
        });
        window.addEventListener('mousemove', function (e) {
            if (!arrastre) return;
            var dx = e.clientX - arrastre.x, dy = e.clientY - arrastre.y;
            if (!arrastre.movio && Math.abs(dx) + Math.abs(dy) < 4) return;
            arrastre.movio = true;
            self.host.classList.add('is-arrastrando');
            self.lienzoWrap.scrollLeft = arrastre.l - dx;
            self.lienzoWrap.scrollTop = arrastre.t - dy;
        });
        window.addEventListener('mouseup', function () {
            if (!arrastre) return;
            arrastre = null;
            self.host.classList.remove('is-arrastrando');
        });

        // Al cambiar el ancho disponible, re-ajustar (sin repintar en cada píxel)
        var t = null;
        window.addEventListener('resize', function () {
            if ((!self.doc && !self._esImagen()) || !self.ajustarAncho) return;
            clearTimeout(t);
            t = setTimeout(function () { self._relayout(); }, 200);
        });
    };

    Visor.prototype._marcarMiniaturas = function () {
        this.host.classList.toggle('is-sin-minis', !!this.sinMinis);
        this.bMinis.classList.toggle('is-on', !this.sinMinis);
        this.bMinis.setAttribute('aria-pressed', this.sinMinis ? 'false' : 'true');
        this.bMinis.title = this.sinMinis ? 'Mostrar miniaturas' : 'Ocultar miniaturas';
    };

    Visor.prototype._escalaActual = function () { return this.zoom || 1; };

    Visor.prototype._zoom = function (z) {
        this.ajustarAncho = false;
        // 0,05: una foto de 3.000 px ajustada al ancho ya queda en ~0,15; con 0,2 de mínimo, «reducir» la agrandaba.
        this.zoom = Math.min(6, Math.max(0.05, z));
        this._relayout();
    };

    Visor.prototype._msg = function (txt, esError) {
        this.aviso.style.display = txt ? 'block' : 'none';
        this.aviso.className = 'stpdf-aviso' + (esError ? ' is-error' : '');
        this.aviso.textContent = txt || '';
    };

    /** Abre un documento y salta a una hoja concreta. */
    Visor.prototype._cargandoOn = function (nombre) {
        this.cargando.querySelector('.stpdf-cargando-tit').textContent = 'Abriendo ' + (nombre || 'el documento') + '…';
        this.cargando.querySelector('.stpdf-barra').classList.add('is-indef');
        this.cargando.querySelector('.stpdf-barra i').style.width = '';
        this.cargando.querySelector('.stpdf-cargando-det').textContent = 'Conectando…';
        this.cargando.classList.add('is-on');
    };
    Visor.prototype._cargandoAvance = function (cargado, total) {
        var barra = this.cargando.querySelector('.stpdf-barra'), det = this.cargando.querySelector('.stpdf-cargando-det');
        if (total > 0) {
            var pct = Math.min(100, Math.round(cargado * 100 / total));
            barra.classList.remove('is-indef');
            barra.querySelector('i').style.width = pct + '%';
            det.textContent = mb(cargado) + ' de ' + mb(total) + ' · ' + pct + ' %';
        } else if (cargado > 0) {
            det.textContent = mb(cargado) + ' descargados';
        }
    };
    Visor.prototype._cargandoOff = function () {
        this.cargando.classList.remove('is-on');
        this._cargandoUrl = null;
        reanudarPrecarga();      // el documento del auditor ya se ve: sigue la precarga
    };

    Visor.prototype.abrir = function (o) {
        var self = this;
        if (!lib()) {
            this._msg('No se pudo cargar PDF.js (revisa /lib/pdfjs).', true);
            return Promise.resolve();
        }
        // Clic repetido sobre el documento que YA se está abriendo: no se reinicia la carga, pero la hoja pedida
        // se recuerda y se abre en ella al terminar (antes se perdía y abría en la hoja 1).
        if (this._cargandoUrl && this._cargandoUrl === o.url && this._prom) {
            if (o.pagina) this._hojaPedida = o.pagina;
            return this._prom;
        }
        var mio = this._turno = (this._turno || 0) + 1;
        this._hojaPedida = null;
        this._evMarcada = null;

        this.url = o.url;
        this.nombre = o.nombre || '';
        if (this.bDescargar) this.bDescargar.disabled = !o.url;
        this.etiquetas = o.etiquetas || {};
        this.evidencia = o.evidencia || null;
        this.rotacion = 0;
        this.ajustarAncho = true;
        this.miniaturasHechas = false;
        this.minis.innerHTML = '';
        this.lblBuscar.innerHTML = '';
        this._avisoEvidencia('');
        this._xmlHoja = null;
        var destino = o.pagina || 1;

        // XML (la factura electrónica del SRI): se muestra como factura, no como imagen.
        if (this.nombre && /\.xml$/i.test(this.nombre)) return this._abrirXml(o, mio);

        // No es PDF (imagen escaneada suelta): se muestra tal cual
        if (this.nombre && !/\.pdf$/i.test(this.nombre)) {
            this.doc = null; this.total = 1; this.pagina = 1; this.paginas = [];
            this._pintarBarra();
            // La imagen va dentro de una "hoja" posicionada: así se le puede marcar encima
            // el trozo citado (recuadros relativos que devuelve el OCR). La hoja (marco) mide lo
            // que ocupa la imagen YA girada; dentro, «giro» lleva la imagen y las marcas y es lo
            // que gira: así las marcas giran con ella y siguen sobre el texto.
            this.lienzoWrap.innerHTML = '';
            var hojaImg = el('div', 'stpdf-page stpdf-page-img');
            var giro = el('div', 'stpdf-img-giro');
            var img = el('img', 'stpdf-img');
            img.alt = '';
            img.draggable = false;
            giro.appendChild(img);
            hojaImg.appendChild(giro);
            this.lienzoWrap.appendChild(hojaImg);
            this.paginas[1] = { wrap: giro, marco: hojaImg, img: img, rendered: true, esImagen: true, w: 0, h: 0 };
            this._msg('');
            this._cargandoUrl = o.url;
            this._cargandoOn(this.nombre);
            this._prom = new Promise(function (listo) {
                img.onload = function () {
                    var p = self.paginas[1];
                    if (mio === self._turno && p && p.img === img) {
                        p.w = img.naturalWidth || 1; p.h = img.naturalHeight || 1;
                        self._relayout();
                    }
                    if (mio === self._turno) self._cargandoOff();
                    listo(null);
                };
                img.onerror = function () {
                    if (mio === self._turno) { self._cargandoOff(); self._msg('No se pudo abrir la imagen.', true); }
                    listo(null);
                };
                img.src = o.url;
            });
            return this._prom;
        }

        this._msg('');
        this._cargandoUrl = o.url;
        this._cargandoOn(this.nombre);
        pausarPrecarga();
        this._prom = abrirDocumento(o.url, function (p) {
            if (mio === self._turno) self._cargandoAvance(p.loaded || 0, p.total || 0);
        }).then(function (doc) {
            // Mientras bajaba se pidió OTRO documento: este ya no se pinta.
            if (mio !== self._turno) return null;
            self.doc = doc;
            self.total = doc.numPages;
            self._msg('');
            return self._construirPaginas().then(function () {
                if (mio !== self._turno) return null;
                // La última hoja que el auditor pidió mientras bajaba gana sobre la del primer clic.
                self.pagina = Math.min(Math.max(1, self._hojaPedida || destino), self.total);
                self._hojaPedida = null;
                self._pintarBarra();
                self._irScroll(self.pagina, false);
                // la carga termina cuando la hoja pedida está pintada, no antes; las miniaturas van
                // DESPUÉS (en un escaneo cada miniatura decodifica la imagen completa y retrasaba la hoja)
                if (self._pintarProvisional(self.pagina)) self._cargandoOff();
                return self._renderPagina(self.pagina).then(function () {
                    if (mio === self._turno) {
                        self._cargandoOff();
                        setTimeout(function () { if (mio === self._turno) self._miniaturas(); }, 250);
                    }
                    if (self.evidencia && mio === self._turno) return self.resaltar(self.evidencia);
                });
            });
        }).catch(function (e) {
            if (mio !== self._turno) return null;
            self._cargandoOff();
            self._msg('No se pudo abrir el documento: ' + (e && e.message ? e.message : e), true);
        });
        return this._prom;
    };

    // ── XML: la factura electrónica del SRI (y cualquier otro XML) ──────────
    // Un <img> no pinta un XML: salía «No se pudo abrir la imagen». Se baja el texto, se lee
    // el comprobante (el SRI lo trae dentro de <autorizacion><comprobante> como CDATA) y se
    // muestra como una factura: emisor, comprador, detalle, totales y pagos. El XML completo
    // queda plegado debajo para quien necesite un campo que no está a la vista.

    Visor.prototype._abrirXml = function (o, mio) {
        var self = this;
        this.doc = null; this.total = 1; this.pagina = 1; this.paginas = [];
        this._pintarBarra();
        this.lienzoWrap.innerHTML = '';
        this._msg('');
        this._cargandoUrl = o.url;
        this._cargandoOn(this.nombre);
        this._prom = fetch(o.url, { credentials: 'same-origin' }).then(function (r) {
            if (!r.ok) throw new Error('HTTP ' + r.status);
            return r.text();
        }).then(function (xml) {
            if (mio !== self._turno) return null;
            self._cargandoOff();
            var hoja = el('div', 'stpdf-xml');
            hoja.appendChild(vistaXml(xml));
            self.lienzoWrap.appendChild(hoja);
            self.lienzoWrap.scrollTop = 0;
            self._xmlHoja = hoja;
            // true: lo citado se buscó aquí; no hay hoja escaneada que mandar al OCR del servidor.
            if (self.evidencia) { self._resaltarXml(self.evidencia); return true; }
            return null;
        }).catch(function (e) {
            if (mio !== self._turno) return null;
            self._cargandoOff();
            self._msg('No se pudo abrir el XML: ' + (e && e.message ? e.message : e), true);
            return null;
        });
        return this._prom;
    };

    /** Marca en la factura la fila o el dato que mejor coincide con el texto citado. */
    Visor.prototype._resaltarXml = function (texto) {
        var hoja = this._xmlHoja;
        if (!hoja) return false;
        Array.prototype.forEach.call(hoja.querySelectorAll('.is-cita'), function (n) { n.classList.remove('is-cita'); });
        var aguja = normalizar(texto);
        if (aguja.length < 3) return false;
        var mejor = null, mejorPuntaje = 0;
        Array.prototype.forEach.call(hoja.querySelectorAll('[data-x-cita]'), function (n) {
            var pajar = normalizar(n.textContent);
            var puntaje = pajar.indexOf(aguja) >= 0 ? 1 : ((tramoAproximado(pajar, aguja) || {}).puntaje || 0);
            if (puntaje > mejorPuntaje) { mejorPuntaje = puntaje; mejor = n; }
        });
        if (!mejor) {
            this._avisoEvidencia('No encontré el texto citado en este XML.');
            return false;
        }
        mejor.classList.add('is-cita');
        if (mejor.closest('details')) mejor.closest('details').open = true;
        mejor.scrollIntoView({ block: 'center' });
        this._avisoEvidencia('');
        return true;
    };

    function tx(tag, cls, texto) {
        var n = el(tag, cls);
        if (texto != null) n.textContent = texto;
        return n;
    }

    function parsearXml(texto) {
        try {
            var d = new DOMParser().parseFromString(texto, 'application/xml');
            return d.getElementsByTagName('parsererror').length ? null : d;
        } catch (e) { return null; }
    }

    function nodoXml(n, nombre) { return n ? n.getElementsByTagName(nombre)[0] || null : null; }
    function textoXml(n, nombre) { var h = nodoXml(n, nombre); return h ? (h.textContent || '').trim() : ''; }
    function hijosXml(n, nombre) { return n ? Array.prototype.slice.call(n.getElementsByTagName(nombre)) : []; }

    function dinero(v) {
        if (v === '' || v == null) return '';
        var x = Number(v);
        return isNaN(x) ? v : x.toLocaleString('es-EC', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    var TIPOS_SRI = {
        factura: 'Factura', notaCredito: 'Nota de crédito', notaDebito: 'Nota de débito',
        comprobanteRetencion: 'Comprobante de retención', guiaRemision: 'Guía de remisión',
        liquidacionCompra: 'Liquidación de compra'
    };
    // Tabla 17 de la ficha técnica del SRI (código de porcentaje del IVA)
    var IVA_SRI = { '0': '0 %', '2': '12 %', '3': '14 %', '4': '15 %', '5': '5 %', '6': 'No objeto', '7': 'Exento', '8': 'Diferenciado', '10': '13 %' };
    // Tabla 24 (formas de pago)
    var PAGOS_SRI = {
        '01': 'Sin utilización del sistema financiero', '15': 'Compensación de deudas', '16': 'Tarjeta de débito',
        '17': 'Dinero electrónico', '18': 'Tarjeta prepago', '19': 'Tarjeta de crédito',
        '20': 'Otros con utilización del sistema financiero', '21': 'Endoso de títulos'
    };

    function vistaXml(texto) {
        var cont = el('div', 'stpdf-xml-cont');
        var doc = parsearXml(texto);
        if (!doc) {
            cont.appendChild(tx('p', 'stpdf-xml-nota', 'El archivo no es un XML bien formado; se muestra tal cual.'));
            cont.appendChild(tx('pre', 'stpdf-xml-crudo', texto));
            return cont;
        }
        var raizXml = doc.documentElement, aut = null, comp = raizXml;
        if (raizXml.localName === 'autorizacion' || nodoXml(raizXml, 'comprobante')) {
            aut = raizXml.localName === 'autorizacion' ? raizXml : (nodoXml(raizXml, 'autorizacion') || raizXml);
            var dentro = parsearXml((textoXml(aut, 'comprobante') || '').trim());
            if (dentro) comp = dentro.documentElement;
        }
        var esSri = !!TIPOS_SRI[comp.localName];
        if (esSri) cont.appendChild(vistaComprobante(comp, aut));
        var det = el('details', 'stpdf-xml-arbol');
        det.appendChild(tx('summary', null, esSri ? 'Ver el XML completo' : 'Contenido del XML'));
        det.appendChild(arbolXml(comp, 0));
        if (!esSri) det.open = true;
        cont.appendChild(det);
        return cont;
    }

    function vistaComprobante(comp, aut) {
        var tipo = TIPOS_SRI[comp.localName];
        var it = nodoXml(comp, 'infoTributaria');
        var info = null;
        Array.prototype.forEach.call(comp.children, function (c) {
            if (!info && /^info/.test(c.localName) && c.localName !== 'infoTributaria' && c.localName !== 'infoAdicional') info = c;
        });
        var caja = el('div', 'stpdf-xml-fact');

        // Encabezado: tipo y número, y si el SRI lo autorizó
        var cab = el('div', 'stpdf-xml-cab');
        var numero = [textoXml(it, 'estab'), textoXml(it, 'ptoEmi'), textoXml(it, 'secuencial')].filter(Boolean).join('-');
        cab.appendChild(tx('div', 'stpdf-xml-tipo', tipo + (numero ? ' ' + numero : '')));
        var estado = aut ? textoXml(aut, 'estado') : '';
        if (estado) cab.appendChild(tx('span', 'stpdf-xml-estado' + (/^AUTORIZAD/i.test(estado) ? ' is-ok' : ' is-bad'), estado));
        if (textoXml(it, 'ambiente') === '1') cab.appendChild(tx('span', 'stpdf-xml-estado is-bad', 'AMBIENTE DE PRUEBAS'));
        caja.appendChild(cab);

        // Datos: quién emite, a quién, cuándo
        var kv = el('div', 'stpdf-xml-kv');
        function dato(etq, valor) {
            if (!valor) return;
            var d = el('div'); d.setAttribute('data-x-cita', '');
            d.appendChild(tx('label', null, etq));
            d.appendChild(tx('span', null, valor));
            kv.appendChild(d);
        }
        var emisor = textoXml(it, 'razonSocial'), comercial = textoXml(it, 'nombreComercial');
        dato('Emisor', emisor + (comercial && comercial !== emisor ? ' (' + comercial + ')' : ''));
        dato('RUC del emisor', textoXml(it, 'ruc'));
        dato('Fecha de emisión', textoXml(info, 'fechaEmision'));
        dato('Comprador', textoXml(info, 'razonSocialComprador') || textoXml(info, 'razonSocialSujetoRetenido'));
        dato('Identificación del comprador', textoXml(info, 'identificacionComprador') || textoXml(info, 'identificacionSujetoRetenido'));
        dato('Dirección del establecimiento', textoXml(info, 'dirEstablecimiento') || textoXml(it, 'dirMatriz'));
        if (comp.localName === 'notaCredito' || comp.localName === 'notaDebito') {
            dato('Comprobante que modifica', textoXml(info, 'numDocModificado'));
            dato('Motivo', textoXml(info, 'motivo') || textoXml(comp, 'razon'));
        }
        dato('Autorización', aut ? [textoXml(aut, 'numeroAutorizacion'), textoXml(aut, 'fechaAutorizacion')].filter(Boolean).join(' · ') : '');
        dato('Clave de acceso', textoXml(it, 'claveAcceso'));
        caja.appendChild(kv);

        // Detalle: lo que se facturó
        var detalles = hijosXml(comp, 'detalle');
        if (detalles.length) {
            var tabla = el('table', 'stpdf-xml-tabla');
            var thead = el('thead'), trh = el('tr');
            ['Código', 'Descripción', 'Cant.', 'P. unitario', 'Desc.', 'Subtotal', 'IVA'].forEach(function (h, i) {
                trh.appendChild(tx('th', i >= 2 ? 'num' : null, h));
            });
            thead.appendChild(trh); tabla.appendChild(thead);
            var tbody = el('tbody');
            detalles.forEach(function (d) {
                var tr = el('tr'); tr.setAttribute('data-x-cita', '');
                tr.appendChild(tx('td', 'cod', textoXml(d, 'codigoPrincipal') || textoXml(d, 'codigoInterno')));
                var desc = tx('td', null, textoXml(d, 'descripcion'));
                hijosXml(d, 'detAdicional').forEach(function (a) {
                    desc.appendChild(tx('div', 'stpdf-xml-adic', (a.getAttribute('nombre') || '') + ': ' + (a.getAttribute('valor') || '')));
                });
                tr.appendChild(desc);
                tr.appendChild(tx('td', 'num', textoXml(d, 'cantidad')));
                tr.appendChild(tx('td', 'num', dinero(textoXml(d, 'precioUnitario'))));
                tr.appendChild(tx('td', 'num', dinero(textoXml(d, 'descuento'))));
                tr.appendChild(tx('td', 'num', dinero(textoXml(d, 'precioTotalSinImpuesto'))));
                var iva = hijosXml(d, 'impuesto').filter(function (i) { return textoXml(i, 'codigo') === '2'; })[0];
                tr.appendChild(tx('td', 'num', iva ? (IVA_SRI[textoXml(iva, 'codigoPorcentaje')] || (textoXml(iva, 'tarifa') + ' %')) +
                    (Number(textoXml(iva, 'valor')) ? ' · ' + dinero(textoXml(iva, 'valor')) : '') : ''));
                tbody.appendChild(tr);
            });
            tabla.appendChild(tbody);
            var envoltura = el('div', 'stpdf-xml-tabla-wrap');
            envoltura.appendChild(tabla);
            caja.appendChild(envoltura);
        }

        // Totales
        var tot = el('div', 'stpdf-xml-totales');
        function total(etq, valor, fuerte) {
            if (valor === '' || valor == null) return;
            var f = el('div', fuerte ? 'is-total' : null); f.setAttribute('data-x-cita', '');
            f.appendChild(tx('span', null, etq));
            f.appendChild(tx('span', 'num', dinero(valor)));
            tot.appendChild(f);
        }
        total('Subtotal sin impuestos', textoXml(info, 'totalSinImpuestos'));
        if (Number(textoXml(info, 'totalDescuento'))) total('Descuento', textoXml(info, 'totalDescuento'));
        hijosXml(info, 'totalImpuesto').forEach(function (t) {
            if (textoXml(t, 'codigo') !== '2') return;
            var pct = IVA_SRI[textoXml(t, 'codigoPorcentaje')] || '';
            total('Base IVA ' + pct, textoXml(t, 'baseImponible'));
            if (Number(textoXml(t, 'valor'))) total('IVA ' + pct, textoXml(t, 'valor'));
        });
        if (Number(textoXml(info, 'propina'))) total('Propina', textoXml(info, 'propina'));
        total(comp.localName === 'notaCredito' ? 'Valor de la nota de crédito' : 'Importe total',
              textoXml(info, 'importeTotal') || textoXml(info, 'valorModificacion') || textoXml(info, 'valorTotal'), true);
        if (tot.children.length) caja.appendChild(tot);

        // Pagos e información adicional
        var pagos = hijosXml(info, 'pago');
        if (pagos.length) {
            var lp = el('div', 'stpdf-xml-lista');
            lp.appendChild(tx('div', 'stpdf-xml-sub', 'Forma de pago'));
            pagos.forEach(function (p) {
                var cod = textoXml(p, 'formaPago');
                var fila = tx('div', null, (PAGOS_SRI[cod] || ('Código ' + cod)) + ' · ' + dinero(textoXml(p, 'total')) +
                    (textoXml(p, 'plazo') ? ' · plazo ' + textoXml(p, 'plazo') + ' ' + textoXml(p, 'unidadTiempo') : ''));
                fila.setAttribute('data-x-cita', '');
                lp.appendChild(fila);
            });
            caja.appendChild(lp);
        }
        var adic = hijosXml(comp, 'campoAdicional');
        if (adic.length) {
            var la = el('div', 'stpdf-xml-lista');
            la.appendChild(tx('div', 'stpdf-xml-sub', 'Información adicional'));
            adic.forEach(function (a) {
                var fila = tx('div', null, (a.getAttribute('nombre') || '') + ': ' + (a.textContent || '').trim());
                fila.setAttribute('data-x-cita', '');
                la.appendChild(fila);
            });
            caja.appendChild(la);
        }
        return caja;
    }

    /** El XML como árbol plegable: nombre del campo y su valor. */
    function arbolXml(n, nivel) {
        var hijos = Array.prototype.filter.call(n.childNodes, function (c) { return c.nodeType === 1; });
        var atributos = Array.prototype.map.call(n.attributes || [], function (a) { return a.name + '="' + a.value + '"'; }).join(' ');
        if (!hijos.length) {
            var hoja = el('div', 'stpdf-xml-hoja'); hoja.setAttribute('data-x-cita', '');
            hoja.appendChild(tx('span', 'stpdf-xml-n', n.localName + (atributos ? ' ' + atributos : '')));
            hoja.appendChild(tx('span', 'stpdf-xml-v', (n.textContent || '').trim()));
            return hoja;
        }
        var d = el('details', 'stpdf-xml-nodo');
        if (nivel < 2) d.open = true;
        d.appendChild(tx('summary', null, n.localName + (atributos ? ' ' + atributos : '')));
        hijos.forEach(function (c) { d.appendChild(arbolXml(c, nivel + 1)); });
        return d;
    }

    /**
     * Arma la pila de hojas: un contenedor por hoja, con su alto real fijado
     * desde el viewport (así la barra de scroll mide bien aunque las hojas aún
     * no estén pintadas). Cada hoja se pinta perezosamente al acercarse.
     */
    Visor.prototype._construirPaginas = function () {
        var self = this;
        this.lienzoWrap.innerHTML = '';
        this.paginas = [];
        var contWidth = this.lienzoWrap.clientWidth || 800;

        var tareas = [];
        for (var n = 1; n <= this.total; n++) {
            (function (num) {
                tareas.push(self.doc.getPage(num).then(function (page) {
                    var base = page.getViewport({ scale: 1, rotation: rotacionDe(page, 0) });
                    return { n: num, w: base.width, h: base.height };
                }));
            })(n);
        }

        return Promise.all(tareas).then(function (dims) {
            dims.sort(function (a, b) { return a.n - b.n; });
            if (self.ajustarAncho) {
                var maxW = 1;
                dims.forEach(function (d) { if (d.w > maxW) maxW = d.w; });
                self.zoom = Math.max(0.2, (contWidth - 34) / maxW);
            }
            dims.forEach(function (d) {
                var rot = self.rotacion % 180 !== 0;
                var w = (rot ? d.h : d.w) * self.zoom;
                var h = (rot ? d.w : d.h) * self.zoom;
                var wrap = el('div', 'stpdf-page');
                wrap.dataset.pag = d.n;
                wrap.style.width = Math.floor(w) + 'px';
                wrap.style.height = Math.floor(h) + 'px';
                var canvas = el('canvas');
                var capa = el('div', 'textLayer');
                wrap.appendChild(canvas);
                wrap.appendChild(capa);
                self.lienzoWrap.appendChild(wrap);
                self.paginas[d.n] = { wrap: wrap, canvas: canvas, capa: capa, rendered: false, w: d.w, h: d.h };
            });
            self._observar();
        });
    };

    /** Observa las hojas y pinta cada una al acercarse a la vista (perezoso). */
    Visor.prototype._observar = function () {
        var self = this;
        if (this._io) { try { this._io.disconnect(); } catch (e) {} }
        if (!('IntersectionObserver' in global)) {
            // Sin soporte: pintar todas (raro en navegadores actuales)
            this.paginas.forEach(function (p, n) { if (p) self._renderPagina(n); });
            return;
        }
        this._io = new IntersectionObserver(function (entradas) {
            entradas.forEach(function (e) {
                if (e.isIntersecting) { self._renderPagina(parseInt(e.target.dataset.pag, 10)); }
            });
        }, { root: this.lienzoWrap, rootMargin: '500px 0px' });
        this.paginas.forEach(function (p) { if (p) self._io.observe(p.wrap); });
    };

    /** Pinta una hoja concreta (canvas + capa de texto). Idempotente. */
    /** Si la hoja 1 de este documento ya se pintó en segundo plano, se muestra al instante
     *  (escalada) mientras llega la versión nítida. Devuelve true si pintó algo. */
    Visor.prototype._pintarProvisional = function (n) {
        var p = this.paginas[n], previo = hoja1[this.url];
        if (n !== 1 || !p || !previo || this.rotacion % 360 !== 0) return false;
        var w = parseInt(p.wrap.style.width, 10), h = parseInt(p.wrap.style.height, 10);
        if (!w || !h) return false;
        p.canvas.width = w; p.canvas.height = h;
        p.canvas.style.width = w + 'px'; p.canvas.style.height = h + 'px';
        p.canvas.getContext('2d').drawImage(previo, 0, 0, w, h);
        p.provisional = true;
        return true;
    };

    Visor.prototype._renderPagina = function (n) {
        var self = this;
        var p = this.paginas[n];
        if (!p || p.rendered || !this.doc) return Promise.resolve();
        p.rendered = true;
        return this.doc.getPage(n).then(function (page) {
            var vp = page.getViewport({ scale: self.zoom, rotation: rotacionDe(page, self.rotacion) });
            var dpr = global.devicePixelRatio || 1;
            // Con la hoja provisional a la vista, la nítida se pinta en OTRO lienzo y se cambia al
            // terminar (redimensionar el lienzo visible lo borraría durante el pintado).
            var lienzo = p.provisional ? document.createElement('canvas') : p.canvas;
            lienzo.width = Math.floor(vp.width * dpr);
            lienzo.height = Math.floor(vp.height * dpr);
            lienzo.style.width = Math.floor(vp.width) + 'px';
            lienzo.style.height = Math.floor(vp.height) + 'px';
            p.wrap.style.width = Math.floor(vp.width) + 'px';
            p.wrap.style.height = Math.floor(vp.height) + 'px';
            var ctx = lienzo.getContext('2d');
            ctx.setTransform(1, 0, 0, 1, 0, 0);
            ctx.clearRect(0, 0, lienzo.width, lienzo.height);
            p.tarea = page.render({
                canvasContext: ctx,
                viewport: vp,
                transform: dpr !== 1 ? [dpr, 0, 0, dpr, 0, 0] : null
            });
            return p.tarea.promise.then(function () {
                p.tarea = null;
                if (lienzo !== p.canvas) { p.wrap.replaceChild(lienzo, p.canvas); p.canvas = lienzo; }
                p.provisional = false;
                p.pintada = true;
                self._esperandoHoja(n, false);
                self._marcarSiEnBlanco(p, n);
                p.capa.innerHTML = '';
                p.capa.style.width = Math.floor(vp.width) + 'px';
                p.capa.style.height = Math.floor(vp.height) + 'px';
                p.capa.style.setProperty('--scale-factor', vp.scale);
                return page.getTextContent().then(function (tc) {
                    var t = lib().renderTextLayer({
                        textContentSource: tc, textContent: tc,
                        container: p.capa, viewport: vp
                    });
                    return t && t.promise ? t.promise : t;
                }).catch(function () { /* la capa de texto es un extra */ });
            });
        }).catch(function (e) {
            if (e && e.name === 'RenderingCancelledException') return;
            p.rendered = false;
        });
    };

    /**
     * Una hoja escaneada casi sin tinta (el reverso de la hoja, que el escáner también digitaliza) se ve blanca y parece que
     * el visor «no fue»: se le pone encima «Hoja N en blanco». Medido el 8-oct-2026 en NA-2916116 (126 hojas, 40 en blanco):
     * con texto, 22–24 % de la hoja con tinta; en blanco, 0–0,5 %. Se mide sobre una copia de 120 px de ancho.
     */
    Visor.prototype._marcarSiEnBlanco = function (p, n) {
        var c = p.canvas;
        if (!c || !c.width) return;
        try {
            var w = 120, h = Math.max(1, Math.round(c.height * w / c.width));
            var t = document.createElement('canvas');
            t.width = w; t.height = h;
            var x = t.getContext('2d');
            x.fillStyle = 'white'; x.fillRect(0, 0, w, h);      // lo transparente cuenta como papel
            x.drawImage(c, 0, 0, w, h);
            var d = x.getImageData(0, 0, w, h).data, oscuros = 0;
            for (var i = 0; i < d.length; i += 4)
                if (0.299 * d[i] + 0.587 * d[i + 1] + 0.114 * d[i + 2] < 200) oscuros++;
            var enBlanco = oscuros / (w * h) < 0.01;
            p.enBlanco = enBlanco;
            var marca = p.wrap.querySelector('.stpdf-blanca');
            if (enBlanco && !marca) p.wrap.appendChild(el('div', 'stpdf-blanca', '<i class="fa fa-file-o" aria-hidden="true"></i> Hoja ' + n + ' en blanco'));
            else if (!enBlanco && marca) marca.parentNode.removeChild(marca);
            // Quien muestra la lista de hojas la puede atenuar (opts.alHojaEnBlanco(hoja, url)).
            if (enBlanco && typeof this.opts.alHojaEnBlanco === 'function') { try { this.opts.alHojaEnBlanco(n, this.url); } catch (e) { } }
        } catch (e) { /* un lienzo que no se puede leer no impide ver la hoja */ }
    };

    /** Re-maqueta todo (zoom / ajuste al ancho / rotación): recalcula tamaños. */
    Visor.prototype._relayout = function () {
        var self = this;
        if (this._esImagen()) return this._relayoutImagen();
        if (!this.doc || !this.paginas.length) return;
        var contWidth = this.lienzoWrap.clientWidth || 800;
        if (this.ajustarAncho) {
            var maxW = 1;
            this.paginas.forEach(function (p) { if (p) { var w = self.rotacion % 180 !== 0 ? p.h : p.w; if (w > maxW) maxW = w; } });
            this.zoom = Math.max(0.2, (contWidth - 34) / maxW);
        }
        // Si la marca de la cita estaba a la vista (o se acaba de poner), vuelve a centrarse:
        // el re-maquetado que sigue a un clic la reponía en su sitio pero fuera de la vista,
        // y el auditor la veía aparecer y «perderse».
        var recentrar = false, vieja = this.lienzoWrap.querySelector('.stpdf-marca:not(.stpdf-marca-rel)');
        if (vieja) {
            var rv = vieja.getBoundingClientRect(), rcv = this.lienzoWrap.getBoundingClientRect();
            recentrar = (rv.bottom > rcv.top && rv.top < rcv.bottom) || (Date.now() - (this._marcadaEn || 0) < 2500);
        }
        this.limpiarMarcas(true);
        this.paginas.forEach(function (p) {
            if (!p) return;
            if (p.tarea) { try { p.tarea.cancel(); } catch (e) {} p.tarea = null; }
            var rot = self.rotacion % 180 !== 0;
            var w = (rot ? p.h : p.w) * self.zoom;
            var h = (rot ? p.w : p.h) * self.zoom;
            p.wrap.style.width = Math.floor(w) + 'px';
            p.wrap.style.height = Math.floor(h) + 'px';
            p.canvas.width = 0; p.canvas.height = 0;
            p.capa.innerHTML = '';
            p.rendered = false;
        });
        this._observar();
        this._pintarBarra();
        // la marca de la cita (capa de texto) vuelve a su sitio con el nuevo tamaño
        var ev = this._evMarcada;
        if (ev) {
            setTimeout(function () { if (self._evMarcada === ev) self.resaltar(ev.texto, !recentrar, ev.pagina); }, 0);
        }
    };

    /** ¿Lo abierto es una imagen suelta (foto o escaneo .jpg/.png), no un PDF? */
    Visor.prototype._esImagen = function () {
        var p = this.paginas[1];
        return !this.doc && !!(p && p.esImagen);
    };

    /**
     * Zoom, ajuste al ancho y giro de una imagen suelta. Antes la barra no hacía nada con ella: todo
     * esto dependía del PDF cargado. La escala es sobre los píxeles de la foto.
     */
    Visor.prototype._relayoutImagen = function () {
        var p = this.paginas[1];
        if (!p || !p.w) return;
        var rot = this.rotacion % 180 !== 0;
        var ancho = rot ? p.h : p.w, alto = rot ? p.w : p.h;
        if (this.ajustarAncho) this.zoom = Math.min(6, Math.max(0.05, ((this.lienzoWrap.clientWidth || 800) - 34) / ancho));
        var z = this.zoom;
        p.marco.style.width = Math.floor(ancho * z) + 'px';
        p.marco.style.height = Math.floor(alto * z) + 'px';
        p.wrap.style.width = Math.floor(p.w * z) + 'px';
        p.wrap.style.height = Math.floor(p.h * z) + 'px';
        p.wrap.style.transform = 'translate(-50%, -50%) rotate(' + this.rotacion + 'deg)';
        this._pintarBarra();
    };

    /**
     * Zoom dejando quieto el punto (x, y de la pantalla) que está bajo el ratón: con Ctrl + rueda se
     * amplía lo que se está mirando, no la esquina de arriba.
     */
    Visor.prototype._zoomEn = function (z, cx, cy) {
        var cont = this.lienzoWrap, rc = cont.getBoundingClientRect();
        var x = cx - rc.left, y = cy - rc.top;
        var fx = (cont.scrollLeft + x) / Math.max(1, cont.scrollWidth);
        var fy = (cont.scrollTop + y) / Math.max(1, cont.scrollHeight);
        this._zoom(z);
        cont.scrollLeft = fx * cont.scrollWidth - x;
        cont.scrollTop = fy * cont.scrollHeight - y;
    };

    /** Scroll del contenedor hasta la hoja n (medido por rects: exacto). */
    Visor.prototype._irScroll = function (n, suave) {
        var p = this.paginas[n];
        if (!p) return;
        var cont = this.lienzoWrap;
        var rw = p.wrap.getBoundingClientRect();
        var rc = cont.getBoundingClientRect();
        var top = Math.max(0, cont.scrollTop + (rw.top - rc.top) - 10);
        try { cont.scrollTo({ top: top, behavior: suave ? 'smooth' : 'auto' }); }
        catch (e) { cont.scrollTop = top; }
        this.pagina = n;
        this._pintarBarra();
    };

    Visor.prototype.irAPagina = function (n, evidencia) {
        var self = this;
        // El documento todavía está bajando: this.doc es el ANTERIOR. Se recuerda la hoja y se abre en ella al
        // terminar; antes el clic en una hoja se perdía («doy clic en las hojas y no se corre», 8-oct-2026).
        if (this._cargandoUrl && this._cargandoUrl === this.url) {
            var pedida = parseInt(n, 10);
            if (!isNaN(pedida)) this._hojaPedida = pedida;
            return this._prom || Promise.resolve();
        }
        if (!this.doc) return Promise.resolve();
        n = parseInt(n, 10);
        if (isNaN(n)) { this.inPag.value = this.pagina; return Promise.resolve(); }
        n = Math.min(Math.max(1, n), this.total);
        this.pagina = n;
        // Primero se va a la hoja y después se pinta. Al revés, en un escaneo grande (126 hojas) la hoja pedida todavía
        // no había bajado y el visor esperaba quieto, sin aviso: «doy clic en las hojas y no se corre» (9-oct-2026).
        // Se va de golpe, no deslizando: deslizar por 80 hojas las pintaba todas al pasar.
        this._irScroll(n, false);
        this._esperandoHoja(n, true);
        return this._renderPagina(n).then(function () {
            self._esperandoHoja(n, false);
            if (self.pagina === n) self._irScroll(n, false);   // ya pintada, por si cambió su alto
            if (evidencia) return self.resaltar(evidencia);
        }, function () { self._esperandoHoja(n, false); });
    };

    /** «Cargando la hoja N…» sobre la hoja a la que se fue y que todavía no está pintada. */
    Visor.prototype._esperandoHoja = function (n, si) {
        var p = this.paginas[n];
        if (!p || !p.wrap) return;
        var m = p.wrap.querySelector('.stpdf-esperando');
        if (si && !m && !p.pintada && !p.provisional) p.wrap.appendChild(el('div', 'stpdf-esperando', '<span class="stpdf-esperando-gira"></span> Cargando la hoja ' + n + '…'));
        else if (!si && m) m.parentNode.removeChild(m);
    };

    /** Baja el documento abierto. Mismo origen: el atributo download fuerza la descarga. */
    Visor.prototype.descargar = function () {
        if (!this.url) return;
        var href = /([?&])inline=true/i.test(this.url)
            ? this.url.replace(/([?&])inline=true/i, '$1inline=false')
            : this.url;
        var a = document.createElement('a');
        a.href = href;
        a.download = this.nombre || '';
        a.rel = 'noopener';
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
    };

    /** Detecta la hoja más visible al hacer scroll y actualiza la barra. */
    Visor.prototype._paginaVisible = function () {
        if (!this.paginas.length) return;
        var rc = this.lienzoWrap.getBoundingClientRect();
        var mid = rc.top + rc.height / 2;
        var mejor = this.pagina, mejorDist = Infinity;
        for (var n = 1; n <= this.total; n++) {
            var p = this.paginas[n];
            if (!p) continue;
            var rw = p.wrap.getBoundingClientRect();
            var d = Math.abs((rw.top + rw.height / 2) - mid);
            if (d < mejorDist) { mejorDist = d; mejor = n; }
        }
        if (mejor !== this.pagina) { this.pagina = mejor; this._pintarBarra(); }
    };

    Visor.prototype._pintarBarra = function () {
        // opts.alCambiarHoja(hoja, total): quien muestra la lista de hojas sigue en cuál está el auditor.
        if (typeof this.opts.alCambiarHoja === 'function' && (this._hojaAvisada !== this.pagina || this._totalAvisado !== this.total)) {
            this._hojaAvisada = this.pagina; this._totalAvisado = this.total;
            try { this.opts.alCambiarHoja(this.pagina, this.total, this.url); } catch (e) { /* la lista es un extra */ }
        }
        this.inPag.value = this.pagina;
        this.lblTotal.textContent = '/ ' + this.total;
        this.bPrev.disabled = this.pagina <= 1;
        this.bNext.disabled = this.pagina >= this.total;
        this.lblZoom.textContent = Math.round(this._escalaActual() * 100) + '%';

        var tags = this.etiquetas[this.pagina] || [];
        this.barTags.innerHTML = '';
        if (tags.length) {
            this.barTags.style.display = 'flex';
            this.barTags.appendChild(el('span', 'stpdf-tags-lbl', 'Esta hoja:'));
            var self = this;
            tags.forEach(function (t) {
                self.barTags.appendChild(el('span', 'st-tipo-chip ' + (t.clase || 'fam-general'), t.texto));
            });
        } else {
            this.barTags.style.display = 'none';
        }
        this._marcarMini();
    };

    // ── Evidencia: localizar, resaltar y recortar un trozo de la hoja ───────

    /** Texto comparable: sin tildes, mayúsculas, sin puntuación y sin espacios de más. */
    function normalizar(t) {
        return (t || '')
            .normalize('NFD').replace(/[̀-ͯ]/g, '')
            .toUpperCase()
            .replace(/[^A-Z0-9]+/g, ' ')
            .trim();
    }

    /**
     * Busca una frase dentro de una hoja y devuelve su recuadro en unidades de
     * PDF: { x, y, w, h }. Devuelve null si no la encuentra.
     */
    Visor.prototype.localizarEnPagina = function (numPagina, texto, soloExacto) {
        var self = this;
        var aguja = normalizar(texto);
        if (!this.doc || aguja.length < 3) return Promise.resolve(null);

        return this._contenidoDe(numPagina).then(function (tc) {
            {
                var pj = pajarDe(tc), pajar = pj.pajar, mapa = pj.mapa;

                // 1) la frase tal cual; 2) el tramo más parecido (la cita del dictamen suele
                // resumir el contrato); 3) sus primeras cuatro palabras.
                // Primero como palabra entera: un RUC también va dentro del número de autorización (49
                // dígitos) y, si esa fila sale antes en la hoja, se marcaba ahí en vez del «R.U.C.».
                var pos = (' ' + pajar + ' ').indexOf(' ' + aguja + ' ');
                if (pos === -1) pos = pajar.indexOf(aguja);
                var fin = pos + aguja.length, puntaje = 1, exacto = pos !== -1;
                // Un número largo (la clave de acceso de 49 dígitos) puede estar en la hoja seguido
                // o en grupos: se compara solo por sus dígitos.
                if (pos === -1 && /^[0-9 ]+$/.test(aguja) && aguja.replace(/ /g, '').length >= 13) {
                    var digitos = '', idxDig = [];
                    for (var k = 0; k < pajar.length; k++) if (pajar[k] !== ' ') { digitos += pajar[k]; idxDig.push(k); }
                    var compacta = aguja.replace(/ /g, ''), pd = digitos.indexOf(compacta);
                    if (pd !== -1) { pos = idxDig[pd]; fin = idxDig[pd + compacta.length - 1] + 1; exacto = true; }
                }
                if (pos === -1 && soloExacto) return null;
                if (pos === -1) {
                    var tramo = tramoAproximado(pajar, aguja);
                    if (tramo) { pos = tramo.ini; fin = tramo.fin; puntaje = tramo.puntaje; }
                }
                if (pos === -1) {
                    var corto = aguja.split(' ').slice(0, 4).join(' ');
                    if (corto.length < 6) return null;
                    pos = pajar.indexOf(corto);
                    if (pos === -1) return null;
                    fin = pos + corto.length; puntaje = 0.5;
                }

                var caja = null;
                mapa.forEach(function (m) {
                    if (m.fin <= pos || m.ini >= fin) return;
                    var it = tc.items[m.idx];
                    var t = it.transform;
                    var x = t[4], y = t[5];
                    var w = it.width || 0, h = it.height || Math.abs(t[3]) || 10;
                    var r = { x0: x, y0: y, x1: x + w, y1: y + h };
                    if (!caja) caja = r;
                    else {
                        caja.x0 = Math.min(caja.x0, r.x0); caja.y0 = Math.min(caja.y0, r.y0);
                        caja.x1 = Math.max(caja.x1, r.x1); caja.y1 = Math.max(caja.y1, r.y1);
                    }
                });
                if (!caja) return null;

                var margen = 3;
                return {
                    x: caja.x0 - margen,
                    y: caja.y0 - margen,
                    w: (caja.x1 - caja.x0) + margen * 2,
                    h: (caja.y1 - caja.y0) + margen * 2,
                    pagina: numPagina,
                    puntaje: puntaje,
                    exacto: exacto
                };
            }
        }).catch(function () { return null; });
    };

    /** Contenido de texto de una hoja (con posiciones), una sola vez por documento. */
    var cacheContenido = typeof WeakMap === 'function' ? new WeakMap() : null;
    Visor.prototype._contenidoDe = function (n) {
        var doc = this.doc;
        if (!doc) return Promise.reject(new Error('sin documento'));
        var porHoja = cacheContenido && cacheContenido.get(doc);
        if (cacheContenido && !porHoja) { porHoja = {}; cacheContenido.set(doc, porHoja); }
        if (porHoja && porHoja[n]) return porHoja[n];
        var p = doc.getPage(n).then(function (page) { return page.getTextContent(); });
        if (porHoja) {
            porHoja[n] = p;
            p.catch(function () { delete porHoja[n]; });
        }
        return p;
    };

    /** El texto normalizado de la hoja y, por cada trozo, de qué item del PDF salió. */
    function pajarDe(tc) {
        var pajar = '', mapa = [];
        tc.items.forEach(function (it, idx) {
            var trozo = normalizar(it.str);
            if (!trozo) return;
            if (pajar) pajar += ' ';
            mapa.push({ ini: pajar.length, fin: pajar.length + trozo.length, idx: idx });
            pajar += trozo;
        });
        return { pajar: pajar, mapa: mapa };
    }

    // Palabras que no distinguen una frase de otra: no cuentan al comparar una cita.
    var VACIAS = {};
    'DE LA EL LOS LAS DEL Y E O U A AL EN CON POR PARA UN UNA UNO QUE SE SU SUS ASI COMO LO NO ES SI LE LES SIN SOBRE'
        .split(' ').forEach(function (w) { VACIAS[w] = true; });

    /** Raíz tosca para que singular y plural cuenten igual (COSMETICO / COSMETICOS). */
    function raiz(w) {
        if (w.length > 5 && /ES$/.test(w)) return w.slice(0, -2);
        if (w.length > 4 && /S$/.test(w)) return w.slice(0, -1);
        return w;
    }

    /**
     * La cita del dictamen casi nunca es literal: resume («Prestaciones con fines de tratamiento
     * cosmético…» por «Prestaciones de salud ambulatorias … con fines de tratamiento cosmético…»).
     * Se busca el tramo MÁS CORTO de la hoja que reúne la mayor parte de sus palabras con
     * contenido. Devuelve { ini, fin, puntaje } (puntaje 0..1, mínimo 0,6) o null.
     */
    function tramoAproximado(pajar, aguja) {
        var claves = {}, nClaves = 0;
        aguja.split(' ').forEach(function (w) {
            if (w.length < 3 || VACIAS[w]) return;
            var r = raiz(w);
            if (claves[r]) return;
            claves[r] = true; nClaves++;
        });
        if (nClaves < 3) return null;
        var pals = [], re = /\S+/g, m;
        while ((m = re.exec(pajar))) pals.push({ r: raiz(m[0]), ini: m.index, fin: m.index + m[0].length });
        var largoMax = aguja.split(' ').length * 2 + 8;
        var mejor = null;
        for (var i = 0; i < pals.length; i++) {
            if (!claves[pals[i].r]) continue;
            var vistas = {}, n = 0;
            for (var j = i; j < pals.length && j - i < largoMax; j++) {
                var r = pals[j].r;
                if (!claves[r] || vistas[r]) continue;
                vistas[r] = true; n++;
                var puntaje = n / nClaves;
                if (!mejor || puntaje > mejor.puntaje + 1e-9 ||
                    (Math.abs(puntaje - mejor.puntaje) < 1e-9 && j - i < mejor.largo))
                    mejor = { ini: pals[i].ini, fin: pals[j].fin, puntaje: puntaje, largo: j - i };
            }
        }
        return mejor && mejor.puntaje >= 0.6 ? mejor : null;
    }

    /** Marca la frase en su hoja y hace scroll hasta ella. Limpia marcas previas. */
    /**
     * sinCentrar/pagina: al RE-marcar tras un re-maquetado (zoom, un panel que se abre o cierra)
     * no se mueve la hoja; la marca vuelve a su sitio. Antes el re-maquetado la borraba y el
     * clic en "ver la cobertura en el anexo" parecía no señalar nada.
     */
    Visor.prototype.resaltar = function (texto, sinCentrar, pagina) {
        var self = this;
        this.limpiarMarcas();
        var n = pagina || this.pagina;
        return this._renderPagina(n).then(function () {
            return self.localizarEnPagina(n, texto);
        }).then(function (bbox) {
            if (!bbox) {
                // Decir la verdad: una hoja escaneada no tiene texto; otra cosa es que la frase no esté.
                return self._contenidoDe(n).then(function (tc) {
                    self._avisoEvidencia(pajarDe(tc).pajar.length > 20
                        ? 'No encontré el texto citado en esta hoja (pág. ' + n + ').'
                        : 'Esta hoja es una imagen escaneada, sin capa de texto: no se puede marcar el trozo.');
                    return null;
                }, function () {
                    self._avisoEvidencia('No se pudo ubicar el fragmento en esta hoja.');
                    return null;
                });
            }
            return self.doc.getPage(n).then(function (page) {
                var vp = page.getViewport({ scale: self.zoom, rotation: rotacionDe(page, self.rotacion) });
                var a = vp.convertToViewportPoint(bbox.x, bbox.y);
                var b = vp.convertToViewportPoint(bbox.x + bbox.w, bbox.y + bbox.h);

                var marca = el('div', 'stpdf-marca');
                marca.style.left = Math.min(a[0], b[0]) + 'px';
                marca.style.top = Math.min(a[1], b[1]) + 'px';
                marca.style.width = Math.abs(b[0] - a[0]) + 'px';
                marca.style.height = Math.abs(b[1] - a[1]) + 'px';
                var wrap = self.paginas[n] ? self.paginas[n].wrap : null;
                if (!wrap) return null;
                wrap.appendChild(marca);

                // Centrar la marca en el contenedor con scroll, midiendo por
                // RECTÁNGULOS (getBoundingClientRect): offsetTop se mide contra el
                // ancestro posicionado —que no es el contenedor de scroll— y metía
                // ~300px de corrimiento (la barra y los chips de arriba). Con rects
                // el cálculo es exacto sin importar la estructura. Se reintenta
                // porque las hojas perezosas pueden asentar su alto un instante
                // después y desplazar la hoja destino.
                var cont = self.lienzoWrap;
                function centrar() {
                    // Si un re-maquetado ya la quitó (y la puso de nuevo), esta marca no está en
                    // la página: medirla daba 0 y devolvía el scroll a la hoja 1.
                    if (!marca.isConnected) return;
                    var rm = marca.getBoundingClientRect();
                    var rc = cont.getBoundingClientRect();
                    var delta = (rm.top + rm.height / 2) - (rc.top + rc.height / 2);
                    cont.scrollTop = Math.max(0, cont.scrollTop + delta);
                }
                if (!sinCentrar) {
                    self._marcadaEn = Date.now();
                    centrar();
                    if (global.requestAnimationFrame) global.requestAnimationFrame(centrar);
                    setTimeout(centrar, 150);
                    setTimeout(centrar, 500);
                }
                self._evMarcada = { texto: texto, pagina: n };
                self._avisoEvidencia(bbox.exacto
                    ? ''
                    : 'La cita del dictamen no es textual: se marcó el pasaje del documento que más se le parece.');
                return bbox;
            });
        });
    };

    /** Quita las marcas. soloPx: deja las relativas (el re-maquetado no las descoloca). */
    Visor.prototype.limpiarMarcas = function (soloPx) {
        if (!soloPx) this._evMarcada = null;
        var viejas = this.lienzoWrap.querySelectorAll(soloPx ? '.stpdf-marca:not(.stpdf-marca-rel)' : '.stpdf-marca');
        Array.prototype.forEach.call(viejas, function (m) { m.parentNode.removeChild(m); });
    };

    /**
     * Marca recuadros RELATIVOS a la hoja n (0..1, origen arriba a la izquierda): es lo
     * que devuelve el OCR del servidor para una hoja escaneada, que no tiene capa de
     * texto donde buscar. En porcentaje: siguen en su lugar con cualquier zoom.
     */
    Visor.prototype.marcarCajas = function (n, cajas) {
        var self = this;
        n = parseInt(n, 10) || 1;
        this.limpiarMarcas();
        var p = this.paginas[n];
        if (!p || !cajas || !cajas.length) return Promise.resolve(false);
        return this._renderPagina(n).then(function () {
            var primera = null;
            cajas.forEach(function (c) {
                var m = el('div', 'stpdf-marca stpdf-marca-rel');
                m.style.left = (c.x * 100) + '%';
                m.style.top = (c.y * 100) + '%';
                m.style.width = (c.w * 100) + '%';
                m.style.height = (c.h * 100) + '%';
                p.wrap.appendChild(m);
                if (!primera) primera = m;
            });
            var cont = self.lienzoWrap;
            function centrar() {
                if (!primera.isConnected) return;
                var rm = primera.getBoundingClientRect(), rc = cont.getBoundingClientRect();
                cont.scrollTop = Math.max(0, cont.scrollTop + (rm.top + rm.height / 2) - (rc.top + rc.height / 2));
            }
            centrar();
            setTimeout(centrar, 150);
            setTimeout(centrar, 500);
            self._avisoEvidencia('');
            return true;
        });
    };

    /** Aviso sobre la hoja (p. ej. "Ubicando el trozo citado…"); vacío lo oculta. */
    Visor.prototype.avisoEvidencia = function (txt) { this._avisoEvidencia(txt || "");  };

    Visor.prototype._avisoEvidencia = function (txt) {
        if (!this._avisoEv) {
            this._avisoEv = el('div', 'stpdf-aviso-ev');
            this.barTags.parentNode.insertBefore(this._avisoEv, this.barTags.nextSibling);
        }
        this._avisoEv.textContent = txt || '';
        this._avisoEv.style.display = txt ? 'block' : 'none';
    };

    /**
     * Recorta la región de la hoja y la devuelve como dataURL: es la miniatura
     * del trozo del documento, para verlo sin abrir el visor entero.
     */
    Visor.prototype.recorteDataUrl = function (numPagina, bbox, anchoDestino) {
        var self = this;
        if (!this.doc || !bbox) return Promise.resolve(null);
        return this.doc.getPage(numPagina).then(function (page) {
            var escala = 2.2;
            var vp = page.getViewport({ scale: escala });
            var lienzo = document.createElement('canvas');
            lienzo.width = Math.ceil(vp.width);
            lienzo.height = Math.ceil(vp.height);
            var tareaRec = page.render({ canvasContext: lienzo.getContext('2d'), viewport: vp });
            return Promise.race([
                tareaRec.promise,
                new Promise(function (r) {
                    setTimeout(function () {
                        try { tareaRec.cancel(); } catch (e) { }
                        r('__sin_render__');
                    }, 7000);
                })
            ])
                .then(function (fin) {
                    if (fin === '__sin_render__') return null;
                    var a = vp.convertToViewportPoint(bbox.x, bbox.y);
                    var b = vp.convertToViewportPoint(bbox.x + bbox.w, bbox.y + bbox.h);
                    var aire = 14 * escala;
                    var x = Math.max(0, Math.min(a[0], b[0]) - aire);
                    var y = Math.max(0, Math.min(a[1], b[1]) - aire);
                    var w = Math.min(lienzo.width - x, Math.abs(b[0] - a[0]) + aire * 2);
                    var h = Math.min(lienzo.height - y, Math.abs(b[1] - a[1]) + aire * 2);
                    if (w < 4 || h < 4) return null;

                    var destino = document.createElement('canvas');
                    var factor = (anchoDestino || 420) / w;
                    destino.width = Math.round(w * factor);
                    destino.height = Math.round(h * factor);
                    var ctx = destino.getContext('2d');
                    ctx.drawImage(lienzo, x, y, w, h, 0, 0, destino.width, destino.height);

                    ctx.fillStyle = 'rgba(255, 214, 0, 0.28)';
                    ctx.strokeStyle = 'rgba(214, 158, 0, 0.9)';
                    ctx.lineWidth = 2;
                    var mx = (Math.min(a[0], b[0]) - x) * factor;
                    var my = (Math.min(a[1], b[1]) - y) * factor;
                    var mw = Math.abs(b[0] - a[0]) * factor;
                    var mh = Math.abs(b[1] - a[1]) * factor;
                    ctx.fillRect(mx, my, mw, mh);
                    ctx.strokeRect(mx, my, mw, mh);

                    return destino.toDataURL('image/png');
                });
        }).catch(function () { return null; });
    };

    // ── Miniaturas ──────────────────────────────────────────────────────────
    Visor.prototype._miniaturas = function () {
        var self = this;
        // Ocultas no se hacen: en un escaneo cada miniatura decodifica la imagen entera.
        if (!this.doc || this.miniaturasHechas || this.sinMinis) return;
        this.miniaturasHechas = true;
        this.minis.innerHTML = '';

        var pintada = {};
        function pintar(celda) {
            var n = parseInt(celda.dataset.pag, 10);
            if (!n || pintada[n]) return;
            pintada[n] = true;
            var c = celda.querySelector('canvas');
            self.doc.getPage(n).then(function (page) {
                var v0 = page.getViewport({ scale: 1 });
                var vp = page.getViewport({ scale: 104 / v0.width });
                c.width = Math.floor(vp.width);
                c.height = Math.floor(vp.height);
                return page.render({ canvasContext: c.getContext('2d'), viewport: vp }).promise;
            }).then(function () { self._marcarMini(); }).catch(function () { pintada[n] = false; });
        }

        var io = ('IntersectionObserver' in global) ? new IntersectionObserver(function (entradas) {
            entradas.forEach(function (e) { if (e.isIntersecting) { pintar(e.target); io.unobserve(e.target); } });
        }, { root: self.minis, rootMargin: '200px' }) : null;

        for (var n = 1; n <= self.total; n++) {
            var celda = el('div', 'stpdf-mini');
            celda.dataset.pag = n;
            var c = el('canvas'); c.width = 104; c.height = 135;
            celda.appendChild(c);
            celda.appendChild(el('span', 'stpdf-mini-num', String(n)));
            if ((self.etiquetas[n] || []).length) celda.appendChild(el('span', 'stpdf-mini-dot'));
            (function (cel) { cel.onclick = function () { self.irAPagina(parseInt(cel.dataset.pag, 10)); }; })(celda);
            self.minis.appendChild(celda);
            if (io) io.observe(celda); else pintar(celda);
        }
        var actual = self.minis.querySelector('.stpdf-mini[data-pag="' + self.pagina + '"]');
        if (actual) pintar(actual);
    };

    Visor.prototype._marcarMini = function () {
        var act = this.minis.querySelector('.stpdf-mini.is-act');
        if (act) act.classList.remove('is-act');
        var n = this.minis.querySelector('.stpdf-mini[data-pag="' + this.pagina + '"]');
        if (n) {
            n.classList.add('is-act');
            if (n.scrollIntoView) n.scrollIntoView({ block: 'nearest' });
        }
    };

    // ── Búsqueda en todo el documento ───────────────────────────────────────
    Visor.prototype._textoDe = function (n) {
        var url = this.url;
        cacheTexto[url] = cacheTexto[url] || {};
        if (cacheTexto[url][n] != null) return Promise.resolve(cacheTexto[url][n]);
        return this.doc.getPage(n)
            .then(function (p) { return p.getTextContent(); })
            .then(function (tc) {
                var t = tc.items.map(function (x) { return x.str; }).join(' ').toLowerCase();
                cacheTexto[url][n] = t;
                return t;
            });
    };

    Visor.prototype.buscar = function (q) {
        var self = this;
        q = (q || '').trim().toLowerCase();
        this.lblBuscar.innerHTML = '';
        if (this._xmlHoja && q.length >= 2) {
            this.lblBuscar.textContent = this._resaltarXml(q) ? '' : 'sin coincidencias';
            return Promise.resolve();
        }
        if (!this.doc || q.length < 2) return Promise.resolve();

        this.lblBuscar.textContent = 'buscando...';
        var pend = [];
        for (var n = 1; n <= this.total; n++) pend.push(n);

        return Promise.all(pend.map(function (n) {
            return self._textoDe(n).then(function (t) {
                var c = 0, i = t.indexOf(q);
                while (i !== -1) { c++; i = t.indexOf(q, i + q.length); }
                return { pagina: n, veces: c };
            }).catch(function () { return { pagina: n, veces: 0 }; });
        })).then(function (res) {
            var hits = res.filter(function (r) { return r.veces > 0; });
            var tot = hits.reduce(function (a, r) { return a + r.veces; }, 0);
            self.lblBuscar.innerHTML = '';
            if (!hits.length) { self.lblBuscar.textContent = 'sin coincidencias'; return; }
            self.lblBuscar.appendChild(
                el('span', null, tot + (tot === 1 ? ' coincidencia en ' : ' coincidencias en ')));
            hits.forEach(function (h) {
                var b = el('button', 'stpdf-hit',
                    'pag. ' + h.pagina + (h.veces > 1 ? ' (' + h.veces + ')' : ''));
                b.onclick = function () { self.irAPagina(h.pagina); };
                self.lblBuscar.appendChild(b);
            });
            self.irAPagina(hits[0].pagina);
        });
    };

    /**
     * Las formas en que el mismo dato puede estar escrito en el papel.
     */
    function variantes(texto) {
        var t = String(texto || '').trim();
        if (!t) return [];
        var v = [t];
        var cie = /^([A-Za-z]\d{2})(\d{1,2})$/.exec(t);
        if (cie) v.push(cie[1] + '.' + cie[2]);
        if (t.indexOf('.') >= 0) v.push(t.replace(/\./g, ''));
        if (/[-\s]/.test(t)) v.push(t.replace(/[-\s]/g, ''));
        return v;
    }

    /**
     * En qué hoja está la frase. Primero la frase tal cual en TODO el documento; si no aparece
     * literal, la hoja con el tramo más parecido. Antes se aceptaba la primera aproximación:
     * «ver la exclusión» caía en la hoja 1 y el numeral citado estaba en la 35.
     */
    function localizarEnDocumento(v, texto) {
        var total = v.doc.numPages;
        function exacta(i) {
            if (i > total) return Promise.resolve(null);
            return v.localizarEnPagina(i, texto, true).then(function (bbox) {
                return bbox ? { pagina: i, bbox: bbox } : exacta(i + 1);
            });
        }
        return exacta(1).then(function (hit) {
            if (hit) return hit;
            var mejor = null;
            function parecida(i) {
                if (i > total) return Promise.resolve(mejor);
                return v.localizarEnPagina(i, texto).then(function (bbox) {
                    if (bbox && (!mejor || bbox.puntaje > mejor.bbox.puntaje)) mejor = { pagina: i, bbox: bbox };
                    return parecida(i + 1);
                });
            }
            return parecida(1);
        });
    }

    Visor.prototype.paginaCompletaDataUrl = function (numPagina, anchoDestino) {
        if (!this.doc) return Promise.resolve(null);
        var n = Math.max(1, Math.min(numPagina || 1, this.doc.numPages));
        return this.doc.getPage(n).then(function (page) {
            var base = page.getViewport({ scale: 1 });
            var escala = (anchoDestino || 420) / base.width;
            var vp = page.getViewport({ scale: escala });
            var lienzo = document.createElement('canvas');
            lienzo.width = Math.max(1, Math.ceil(vp.width));
            lienzo.height = Math.max(1, Math.ceil(vp.height));
            var ctx = lienzo.getContext('2d');
            ctx.fillStyle = '#fff';
            ctx.fillRect(0, 0, lienzo.width, lienzo.height);
            var tarea = page.render({ canvasContext: ctx, viewport: vp });
            return Promise.race([
                tarea.promise.then(function () { return lienzo.toDataURL('image/jpeg', 0.75); }),
                new Promise(function (r) {
                    setTimeout(function () {
                        try { tarea.cancel(); } catch (e) { }
                        r(null);
                    }, 6000);
                })
            ]);
        }).catch(function () { return null; });
    };

    function miniaturaDeEvidencia(url, numPagina, texto, anchoDestino) {
        if (!lib()) return Promise.resolve(null);
        return abrirDocumento(url).then(function (doc) {
            var v = Object.create(Visor.prototype);
            v.doc = doc; v.zoom = 1; v.rotacion = 0;

            var formas = variantes(texto);
            function porFormas(i) {
                if (i >= formas.length) return Promise.resolve(null);
                var intento = numPagina
                    ? v.localizarEnPagina(numPagina, formas[i]).then(function (bb) {
                          return bb ? { pagina: numPagina, bbox: bb } : null;
                      })
                    : localizarEnDocumento(v, formas[i]);
                return intento.then(function (h) { return h || porFormas(i + 1); });
            }
            var buscar = porFormas(0);

            return buscar.then(function (hallazgo) {
                if (hallazgo) {
                    return v.recorteDataUrl(hallazgo.pagina, hallazgo.bbox, anchoDestino)
                        .then(function (d) { return d ? { img: d, exacto: true } : null; });
                }
                return v.paginaCompletaDataUrl(numPagina || 1, anchoDestino)
                    .then(function (d) { return d ? { img: d, exacto: false } : null; });
            });
        }).catch(function () { return null; });
    }

    /** En qué página aparece la frase; null si no está en ninguna. */
    function paginaDeEvidencia(url, texto) {
        if (!lib()) return Promise.resolve(null);
        return abrirDocumento(url).then(function (doc) {
            var v = Object.create(Visor.prototype);
            v.doc = doc; v.zoom = 1; v.rotacion = 0;
            return localizarEnDocumento(v, texto).then(function (h) {
                return h ? h.pagina : null;
            });
        }).catch(function () { return null; });
    }

    var cachePortadas = {};

    function portadaDataUrl(url, anchoDestino) {
        if (!lib()) return Promise.resolve(null);
        if (cachePortadas[url]) return cachePortadas[url];

        var ancho = anchoDestino || 150;
        cachePortadas[url] = abrirDocumento(url).then(function (doc) {
            return doc.getPage(1).then(function (page) {
                var base = page.getViewport({ scale: 1 });
                var escala = ancho / base.width;
                var vp = page.getViewport({ scale: escala });

                var lienzo = document.createElement('canvas');
                lienzo.width = Math.max(1, Math.floor(vp.width));
                lienzo.height = Math.max(1, Math.floor(vp.height));
                var ctx = lienzo.getContext('2d');
                ctx.fillStyle = '#fff';
                ctx.fillRect(0, 0, lienzo.width, lienzo.height);

                var tarea = page.render({ canvasContext: ctx, viewport: vp });
                return Promise.race([
                    tarea.promise.then(function () {
                        return lienzo.toDataURL('image/jpeg', 0.72);
                    }),
                    new Promise(function (resolve) {
                        setTimeout(function () {
                            try { tarea.cancel(); } catch (e) { }
                            resolve(null);
                        }, 6000);
                    })
                ]);
            });
        }).catch(function () {
            delete cachePortadas[url];
            return null;
        });

        return cachePortadas[url];
    }

    global.StPdfViewer = {
        create: function (host, opts) {
            var v = new Visor(host, opts);
            if (opts && opts.url) v.abrir(opts);
            return v;
        },
        miniatura: miniaturaDeEvidencia,
        portada: portadaDataUrl,
        paginaDe: paginaDeEvidencia,
        precargar: precargar
    };
})(window);
