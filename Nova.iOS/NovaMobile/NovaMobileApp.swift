import SwiftUI

@main
struct NovaMobileApp: App {
    @StateObject private var vm = NovaViewModel()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            ContentView(vm: vm)
                .onChange(of: scenePhase) { _, newPhase in
                    vm.handleScenePhase(newPhase)
                }
                .onAppear {
                    vm.handleScenePhase(.active)
                }
        }
    }
}
