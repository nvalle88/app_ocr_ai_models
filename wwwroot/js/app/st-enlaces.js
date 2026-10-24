// El estándar para abrir otro sistema (Zendesk, Armonix…) desde Nexus: cada enlace a[data-ventana] abre en una PESTAÑA del
// mismo navegador, una por sistema: el siguiente clic a Zendesk reusa la pestaña de Zendesk en vez de abrir otra (antes era una
// ventana emergente sin barra, que parecía otro navegador). Con Ctrl o Shift, o si el navegador bloquea la apertura, queda el
// comportamiento normal del enlace (target=_blank). El botón lo arma EnlacesSistemas.Boton (C#); quien arme enlaces en JS, igual.
(function () {
    document.addEventListener('click', function (e) {
        var a = e.target.closest ? e.target.closest('a[data-ventana]') : null;
        if (!a || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
        var w = window.open(a.href, 'nexus-' + a.getAttribute('data-ventana'));
        if (!w) return;
        e.preventDefault();
        try { w.opener = null; } catch (x) { /* otra página: ya no hay vínculo */ }
        try { w.focus(); } catch (x) { /* nada */ }
    });
})();
