'use strict';
// Fork patch: the Fans widget's texts (widgets/fans.js, its list in Settings), in English and Spanish.
// Loads after locale-zz-night.js and uses its deep merge (check-release.py parses the literal below).
window.PhoneBoxLocaleData = Object.assign(pbNightMerge(window.PhoneBoxLocaleData || {}, {
  "en": {
    "strings": {
      "panel.fans.title": "Fans",
      "panel.fans.gpu": "Graphics card",
      "panel.fans.noData": "no data",
      "panel.fans.stopped": "stopped",
      "panel.fans.offline": "PC not connected",
      "panel.fans.closed": "HWiNFO is closed",
      "panel.fans.silent": "HWiNFO sends no fans",
      "panel.fans.full1": "1 at full speed",
      "panel.fans.fullN": "{n} at full speed",
      "panel.fans.off1": "1 stopped",
      "panel.fans.offN": "{n} stopped",
      "panel.fans.setup": "Open HWiNFO on the computer and tick the fans in Sensor settings › HWiNFO Gadget",
      "panel.fans.none": "No fans to show",
      "s.fans.show": "Show",
      "s.fans.name": "Name",
      "s.fans.max": "Top speed (RPM)",
      "s.fans.fromAsus": "Auto: {n}",
      "s.fans.fromCard": "the card's own %",
      "s.fans.unknown": "not known",
      "s.fans.hint": "Leave a top speed empty (Auto) to use the one Armoury Crate measured; the percentage is the speed now compared with it. A fan without one shows only its RPM.",
      "s.fans.closed": "HWiNFO is closed. Open it with its sensors window to see the mainboard's fans here.",
      "s.fans.silent": "HWiNFO is open but sends no fans. In its sensors window: settings › HWiNFO Gadget, turn on reporting and tick each fan.",
      "s.fans.none": "No fans found yet.",
      "s.fans.failed": "The list could not be loaded."
    }
  },
  "es": {
    "strings": {
      "panel.fans.title": "Ventiladores",
      "panel.fans.gpu": "Placa de video",
      "panel.fans.noData": "sin datos",
      "panel.fans.stopped": "detenido",
      "panel.fans.offline": "PC desconectada",
      "panel.fans.closed": "HWiNFO cerrado",
      "panel.fans.silent": "HWiNFO no envía ventiladores",
      "panel.fans.full1": "1 al máximo",
      "panel.fans.fullN": "{n} al máximo",
      "panel.fans.off1": "1 detenido",
      "panel.fans.offN": "{n} detenidos",
      "panel.fans.setup": "Abrí HWiNFO en la PC y marcá los ventiladores en la configuración de sensores › HWiNFO Gadget",
      "panel.fans.none": "No hay ventiladores para mostrar",
      "s.fans.show": "Mostrar",
      "s.fans.name": "Nombre",
      "s.fans.max": "Máximo (RPM)",
      "s.fans.fromAsus": "Auto: {n}",
      "s.fans.fromCard": "el % de la placa",
      "s.fans.unknown": "sin dato",
      "s.fans.hint": "Dejá un máximo vacío (Auto) para usar el que midió Armoury Crate; el porcentaje compara la velocidad del momento con ese máximo. Un ventilador sin máximo muestra solo sus RPM.",
      "s.fans.closed": "HWiNFO está cerrado. Abrilo con su ventana de sensores para ver acá los ventiladores de la placa madre.",
      "s.fans.silent": "HWiNFO está abierto pero no envía ventiladores. En su ventana de sensores: configuración › HWiNFO Gadget, habilitá los informes y marcá cada ventilador.",
      "s.fans.none": "Todavía no se encontraron ventiladores.",
      "s.fans.failed": "No se pudo cargar la lista."
    },
    "catalog": {
      "Fans": "Ventiladores",
      "The computer's fans: speed, percentage of their top speed and name, as turning fans or bars. Needs HWiNFO (free) open, with the fans ticked under HWiNFO Gadget; top speeds come from Armoury Crate.": "Los ventiladores de la PC: velocidad, porcentaje de su máximo y nombre, con ventiladores que giran o con barras. Necesita HWiNFO (gratis) abierto, con los ventiladores marcados en HWiNFO Gadget; los máximos salen de Armoury Crate.",
      "Turning fans": "En movimiento",
      "Bars": "Barras",
      "Fans to show": "Ventiladores"
    }
  }
}));
