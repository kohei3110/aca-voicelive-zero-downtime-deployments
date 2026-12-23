(() => {
  let audible = false;
  const gates = [];
  document.addEventListener('DOMContentLoaded', () => {
    document.querySelectorAll('audio').forEach(element => { element.muted = !audible; });
  });
  const connect = AudioNode.prototype.connect;
  AudioNode.prototype.connect = function (destination, ...args) {
    if (!(destination instanceof AudioDestinationNode)) return connect.call(this, destination, ...args);
    const gate = this.context.createGain();
    gate.gain.value = audible ? 1 : 0;
    connect.call(this, gate, ...args);
    connect.call(gate, destination);
    gates.push(gate);
    return destination;
  };
  const play = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function (...args) {
    if (this.id === 'remote-audio') this.muted = !audible;
    return play.apply(this, args);
  };
  window.__demoAudible = (value) => {
    audible = value;
    for (const gate of gates) gate.gain.setValueAtTime(value ? 1 : 0, gate.context.currentTime);
    document.querySelectorAll('audio').forEach(element => { element.muted = !value; });
  };
})();
